import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { createRequire } from "node:module";
import path from "node:path";

function loopback(name) {
  const url = new URL(process.env[name]);
  assert.equal(url.origin, `http://127.0.0.1:${url.port}`, `${name} must point to a local fixture`);
  return url.origin;
}

const web = loopback("COP_PUBLIC_DEMO_WEB_URL");
const inbox = loopback("COP_PUBLIC_DEMO_INBOX_URL");
const erp = loopback("COP_PUBLIC_DEMO_ERP_URL");
const admin = process.env.COP_PUBLIC_DEMO_ADMIN;
const password = process.env.COP_PUBLIC_DEMO_ADMIN_PASSWORD;
assert.ok(admin?.endsWith("@example.test") && password, "Use a synthetic ERP account");
const appDir = path.resolve(process.env.COP_E2E_APP_DIR ?? "../paid-welcome-app");
const { chromium, expect } = createRequire(path.join(appDir, "package.json"))("playwright/test");
const email = `resend-${randomUUID()}@example.test`;
const otherEmail = `do-not-send-${randomUUID()}@example.test`;
const trace = "/api/auth/erp/subscriptions";
const checkout = "/api/auth/paid-activation/demo";

async function messagesFor(address) {
  const response = await fetch(`${inbox}/api/v1/messages`);
  assert.ok(response.ok);
  return (await response.json()).messages.filter(message => message.To.some(recipient => recipient.Address === address));
}

async function linksFor(address, paymentId) {
  const links = [];
  for (const message of await messagesFor(address)) {
    const item = await fetch(`${inbox}/api/v1/message/${message.ID}`).then(response => response.json());
    const target = item.Text.split(/\s+/).find(part => part.startsWith(`${web}/activar-membresia#`));
    if (!target) continue;
    const proof = new URLSearchParams(new URL(target).hash.slice(1));
    if (proof.get("paymentId") === paymentId) links.push({ token: proof.get("token"), text: item.Text });
  }
  return links;
}

const browser = await chromium.launch();
try {
  const buyer = await browser.newContext({ locale: "es-CO", reducedMotion: "reduce" });
  await buyer.route(url => url.origin !== web, route => route.abort());
  const page = await buyer.newPage();
  await page.goto(`${web}/membresia`);
  await page.locator(".m-summary").getByRole("button", { name: /^Continuar/ }).click();
  await page.locator("#m-name").fill("Comprador de prueba local");
  await page.locator("#m-email").fill(email);
  await page.locator("#m-card").fill("4242424242424242");
  await page.locator("#m-exp").fill("1234");
  await page.locator("#m-csc").fill("123");
  const confirmedResponse = page.waitForResponse(response => new URL(response.url()).pathname === `${checkout}/confirm-public`
    && response.request().method() === "POST");
  await page.getByRole("button", { name: "Confirmar pago simulado" }).click();
  const confirmed = await confirmedResponse;
  assert.equal(confirmed.status(), 202);
  const { paymentId, supportReference } = await confirmed.json();
  const { checkoutKey } = confirmed.request().postDataJSON();
  const detail = `${trace}/${paymentId}`;
  const resend = `${detail}/resend-email`;
  await expect.poll(async () => (await linksFor(email, paymentId)).length, { timeout: 25000 }).toBe(1);
  const original = (await linksFor(email, paymentId))[0];
  assert.ok(original.token);

  const staff = await browser.newContext({ locale: "es-CO", viewport: { width: 1440, height: 900 }, serviceWorkers: "block" });
  await staff.route("**/*", route => new URL(route.request().url()).origin === erp ? route.continue() : route.abort());
  await staff.route("**/api/v1/**", route => route.fulfill({ json: new URL(route.request().url()).pathname === "/api/v1/me/context"
    ? { userId: "qa", employeeId: null, professionalId: null, organization: null, isProfessional: false,
        onboardingCompleted: true, clinics: [], activeClinicId: null }
    : [] }));
  const login = await staff.request.post(`${erp}/api/auth/login`, { data: { email: admin, password, application: "erp" } });
  assert.equal(login.status(), 200);
  const { accessToken } = await login.json();
  const headers = { authorization: `Bearer ${accessToken}` };
  const staffPage = await staff.newPage();
  await staffPage.goto(erp + `/subscriptions/${paymentId}`);
  await expect(staffPage.getByRole("region", { name: "Correo de acceso" })).toContainText("Aceptado por el servidor SMTP");
  const initial = await (await staff.request.get(erp + detail, { headers })).json();
  const requestedAt = Date.parse(initial.email.lastRequestedAt);
  assert.ok(Number.isFinite(requestedAt));
  await expect.poll(() => Date.now(), { timeout: 10000 }).toBeGreaterThan(requestedAt + 5000);

  const results = await Promise.all([1, 2].map(() => staff.request.post(erp + resend, { headers, data: { email: otherEmail } })));
  assert.deepEqual(results.map(result => result.status()).sort(), [202, 409],
    "One authorized request queues a fresh email, while a concurrent duplicate does not");
  assert.deepEqual(await results.find(result => result.status() === 202).json(), { status: "queued" });
  assert.equal((await buyer.request.post(web + resend)).status(), 401, "Unauthenticated resend is blocked");
  assert.equal((await staff.request.post(`${erp}${trace}/${randomUUID()}/resend-email`, { headers })).status(), 404);
  await expect.poll(async () => (await linksFor(email, paymentId)).length, { timeout: 25000 }).toBe(2);
  const replacement = (await linksFor(email, paymentId)).find(item => item.token !== original.token);
  assert.ok(replacement?.token);
  assert.ok(replacement.text.includes(supportReference));
  assert.equal((await messagesFor(otherEmail)).length, 0, "The recipient comes only from the saved membership");

  const prepare = token => buyer.request.post(`${web}${checkout}/prepare`, { data: { paymentId, token } });
  assert.equal((await prepare(original.token)).status(), 400, "Old link was invalidated");
  assert.equal((await prepare(replacement.token)).status(), 204, "New link can be opened");
  await expect.poll(async () => {
    const response = await staff.request.get(erp + detail, { headers });
    const updated = await response.json();
    return Date.parse(updated.email.lastRequestedAt) > requestedAt
      && updated.events.filter(event => event.kind === "smtp_accepted").length >= 2;
  }).toBe(true);
  await staffPage.reload();
  await expect(staffPage.getByRole("region", { name: "Correo de acceso" })).toContainText("Aceptado por el servidor SMTP");

  const expired = await buyer.request.post(`${web}${checkout}/membership-events`, { data: {
    paymentId, checkoutKey, kind: "expire", expectedRevision: 0, eventId: randomUUID(),
  } });
  assert.equal(expired.status(), 200);
  assert.equal((await staff.request.post(erp + resend, { headers })).status(), 409, "Expired membership cannot send an activation link");
  console.log("ERP resend queued exactly one new welcome email, protected the recipient, rotated the invitation, and updated the trace.");
} finally {
  await browser.close();
}
