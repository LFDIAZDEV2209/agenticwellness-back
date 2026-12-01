import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { createRequire } from "node:module";
import { setTimeout as delay } from "node:timers/promises";
import path from "node:path";

// Checkout y correo reales contra una instancia aislada de Auth. No se envía
// nada fuera del buzón de captura ni se visita el dominio HTTPS de la prueba.
const loopback = (name) => {
  const url = new URL(process.env[name]);
  assert.equal(url.origin, `http://127.0.0.1:${url.port}`);
  return url.origin;
};
const web = loopback("COP_E2E_PAID_WEB_URL");
const inbox = loopback("COP_E2E_PAID_INBOX_URL");
const welcomeOrigin = new URL(process.env.COP_E2E_PAID_WELCOME_ORIGIN).origin;
const stage = new URL(welcomeOrigin).hostname !== "127.0.0.1";
if (stage) assert.equal(welcomeOrigin, "https://paid-welcome.example.test");
const buyer = process.env.COP_E2E_PAID_BUYER;
const otherBuyer = process.env.COP_E2E_PAID_OTHER_BUYER;
for (const email of [buyer, otherBuyer]) assert.match(email ?? "", /^[a-z0-9-]+@example\.test$/);
assert.notEqual(buyer, otherBuyer);

const appDir = path.resolve(process.env.COP_E2E_APP_DIR ?? "../paid-welcome-app");
const requireFromApp = createRequire(path.join(appDir, "package.json"));
const { chromium, expect } = requireFromApp("playwright/test");
const base = "/api/auth/paid-activation/demo";
const native = `${base}/app`;
const password = "Synthetic-QA9!password";

async function checkout(page, email, expectedStatus = 202) {
  await page.goto(`${web}/membresia`);
  await page.locator('label.m-plan:has(input[value="monthly"])').click();
  await page.getByRole("button", { name: "Continuar a la demostración" }).click();
  await page.getByRole("textbox", { name: "Correo electrónico", exact: true }).fill(email);
  await page.locator("#m-card").fill("4242 4242 4242 4242");
  await page.locator("#m-ccname").fill("Persona de Prueba");
  await page.locator("#m-exp").fill("12/34");
  await page.locator("#m-csc").fill("123");
  const pending = page.waitForResponse((response) =>
    new URL(response.url()).pathname === `${base}/confirm` && response.request().method() === "POST");
  await page.getByRole("button", { name: "Confirmar pago simulado" }).click();
  const response = await pending;
  assert.equal(response.status(), expectedStatus, "Estado de confirmación del checkout");
  if (expectedStatus !== 202) {
    await expect(page.getByRole("alert")).toBeVisible();
    return null;
  }
  await expect(page.getByRole("heading", { name: "Revisa tu correo" })).toBeVisible();
  return response.request().postDataJSON();
}

async function messagesFor(email, paymentId) {
  const response = await fetch(`${inbox}/api/v1/messages`);
  assert.ok(response.ok, "Buzón local disponible");
  const { messages } = await response.json();
  const result = [];
  for (const message of messages.filter(entry => entry.To.some(recipient => recipient.Address === email))) {
    const item = await fetch(`${inbox}/api/v1/message/${message.ID}`).then(response => response.json());
    const target = item.Text.split(/\s+/).find(part => part.startsWith(`${welcomeOrigin}/activar-membresia#`));
    if (!target) continue;
    const url = new URL(target);
    const payload = new URLSearchParams(url.hash.slice(1));
    if (payload.get("paymentId") !== paymentId) continue;
    assert.equal(url.search, "", "La prueba solo viaja en el fragmento");
    assert.ok(item.HTML.includes("activar-membresia#paymentId="), "Alternativa HTML con el enlace");
    assert.ok(item.Text.includes(stage ? "Abrir la app" : "Activa tu membresía"), "CTA del modo de activación");
    assert.equal(payload.get("lang"), "es");
    assert.ok(payload.get("token"));
    result.push({ paymentId, token: payload.get("token") });
  }
  return result;
}

async function waitForMail(email, paymentId, count, previousToken) {
  await expect.poll(async () => (await messagesFor(email, paymentId)).length, {
    message: "El correo de bienvenida llegó al buzón SMTP local", timeout: 12000,
  }).toBe(count);
  const link = (await messagesFor(email, paymentId)).find(message => message.token !== previousToken);
  assert.ok(link, "La última solicitud emitió un enlace nuevo");
  return link;
}

const browser = await chromium.launch();
const context = await browser.newContext({ viewport: { width: 390, height: 844 } });
const page = await context.newPage();
const post = (pathname, data, token) => page.request.post(`${web}${pathname}`, {
  data, headers: token ? { Authorization: `Bearer ${token}` } : {},
});
const get = (pathname, token) => page.request.get(`${web}${pathname}`, {
  headers: token ? { Authorization: `Bearer ${token}` } : {},
});
const prepare = (proof) => post(`${native}/prepare`, proof);
const redeem = (setupTicket, token) => post(`${native}/redeem`, { setupTicket }, token);
const status = (token) => get(`${native}/status`, token);

async function login(email) {
  const response = await post("/api/auth/login", { email, password, application: "app", rememberMe: false });
  assert.equal(response.status(), 200, "Sesión normal de la app tras activar");
  return (await response.json()).accessToken;
}

async function prepareView(proof, expectedStatus) {
  const response = await prepare(proof);
  assert.equal(response.status(), 200, "El enlace recibido prepara la activación dentro de la app");
  assert.equal(response.headers()["set-cookie"], undefined);
  assert.match(response.headers()["cache-control"], /no-store/);
  const view = await response.json();
  assert.equal(view.status, expectedStatus);
  assert.ok(view.setupTicket);
  return view;
}

async function createAccount(email, proof) {
  const first = await prepareView(proof, "setup_required");
  const second = await prepareView(proof, "setup_required");
  assert.equal(first.email, email);
  assert.notEqual(first.setupTicket, second.setupTicket);
  assert.equal(first.documents.length, 2);
  const details = {
    setupTicket: first.setupTicket, firstName: "Persona", lastName: "Prueba",
    emergencyName: "Contacto sintético", emergencyPhone: "+12025550102", password,
    versionIds: first.documents.map(document => document.versionId),
  };
  const complete = (data) => post(`${native}/complete`, data);
  const invalid = await complete({ ...details, versionIds: [randomUUID(), randomUUID()] });
  assert.equal(invalid.status(), 409);
  assert.equal((await invalid.json()).code, "document_version_changed");
  const [attempt1, attempt2] = await Promise.all([complete(details), complete(details)]);
  for (const attempt of [attempt1, attempt2]) {
    assert.equal(attempt.status(), 200, "La misma prueba permite recuperación de respuesta perdida");
    assert.equal((await attempt.json()).status, "linked");
  }
  assert.equal((await complete({ ...details, setupTicket: second.setupTicket })).status(), 400);
  assert.equal((await prepare(proof)).status(), 400, "El enlace original no puede volver a activarse");
  const accessToken = await login(email);
  const journey = await status(accessToken);
  assert.equal(journey.status(), 200);
  assert.deepEqual(await journey.json(), { hasPaidJourney: true });
  return accessToken;
}

try {
  const checkoutProof = await checkout(page, buyer);
  let link = await waitForMail(buyer, checkoutProof.paymentId, 1);
  if (stage) {
    await checkout(await context.newPage(), "blocked@example.test", 403);
    assert.equal((await post(`${base}/confirm`, { ...checkoutProof, paymentId: randomUUID(), checkoutKey: null })).status(), 400);
    assert.equal((await post(`${base}/resend`, { paymentId: checkoutProof.paymentId })).status(), 400);
    assert.equal((await post(`${base}/confirm`, checkoutProof)).status(), 202);
    await delay(5100);
    assert.equal((await post(`${base}/resend`, { ...checkoutProof, checkoutKey: randomUUID() })).status(), 202);
    await delay(1200);
    assert.equal((await messagesFor(buyer, checkoutProof.paymentId)).length, 1, "El reenvío requiere el recibo correcto");
    assert.equal((await post(`${base}/resend`, checkoutProof)).status(), 202);
    const rotated = await waitForMail(buyer, checkoutProof.paymentId, 2, link.token);
    assert.equal((await prepare(link)).status(), 400, "Reenviar invalida el enlace anterior");
    link = rotated;
  }
  assert.equal((await prepare({ ...link, token: "not-a-ticket" })).status(), 400);
  assert.equal((await status()).status(), 401);
  const buyerToken = await createAccount(buyer, link);
  const secondCheckout = await checkout(await context.newPage(), otherBuyer);
  const wrongToken = await createAccount(otherBuyer, await waitForMail(otherBuyer, secondCheckout.paymentId, 1));

  const returningCheckout = await checkout(await context.newPage(), buyer);
  const returningLink = await waitForMail(buyer, returningCheckout.paymentId, 1);
  const existing = await prepareView(returningLink, "sign_in_required");
  assert.equal(existing.email, buyer);
  assert.equal((await redeem(existing.setupTicket)).status(), 401);
  assert.equal((await redeem(existing.setupTicket, wrongToken)).status(), 400);
  const linked = await redeem(existing.setupTicket, buyerToken);
  assert.equal(linked.status(), 200);
  assert.equal((await linked.json()).status, "linked");
  assert.equal((await redeem(existing.setupTicket, wrongToken)).status(), 400, "El ticket vinculado no permite usar otra cuenta");
  assert.equal((await redeem(existing.setupTicket, buyerToken)).status(), 200);
  assert.equal((await prepare(returningLink)).status(), 400);
  console.log(`OK checkout, SMTP ${stage ? "STARTTLS en Staging" : "loopback"}, y activación nativa nueva y existente`);
} finally {
  await browser.close();
}
