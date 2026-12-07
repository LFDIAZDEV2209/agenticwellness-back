import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { createRequire } from "node:module";
import path from "node:path";

function loopback(name) {
  const url = new URL(process.env[name]);
  assert.equal(url.origin, `http://127.0.0.1:${url.port}`, `${name} must point to a local QA fixture`);
  return url.origin;
}

const web = loopback("COP_CHECKOUT_QA_ORIGIN");
const app = loopback("COP_MANUAL_ACTIVATION_QA_APP");
const playwrightRoot = process.env.COP_PLAYWRIGHT_APP_DIR;
assert.ok(playwrightRoot && path.isAbsolute(playwrightRoot), "Set COP_PLAYWRIGHT_APP_DIR to an absolute path.");
const { chromium } = createRequire(path.join(playwrightRoot, "package.json"))("playwright");
const email = `qa-browser-activation-${randomUUID()}@example.test`;
const password = "QaBrowser!7264";
const browser = await chromium.launch();

try {
  const context = await browser.newContext({ locale: "es-CO", viewport: { width: 390, height: 844 } });
  await context.route("**/*", async route => {
    const origin = new URL(route.request().url()).origin;
    if (origin === web || origin === app) await route.continue();
    else await route.abort();
  });
  const page = await context.newPage();
  page.setDefaultTimeout(10000);
  const postTo = (suffix) => page.waitForResponse(response =>
    response.request().method() === "POST" && new URL(response.url()).pathname.endsWith(suffix));
  await page.goto(web + "/membresia");
  await page.locator(".m-summary").getByRole("button", { name: "Continuar a la demostración" }).click();
  await page.locator("#m-name").fill("QA Browser");
  await page.locator("#m-email").fill(email);
  await page.locator("#m-card").fill("4242424242424242");
  await page.locator("#m-ccname").fill("QA Browser");
  await page.locator("#m-exp").fill("1234");
  await page.locator("#m-csc").fill("123");
  const confirming = postTo("/confirm-public");
  await page.getByRole("button", { name: "Confirmar pago simulado" }).click();
  const confirmation = await confirming;
  assert.equal(confirmation.status(), 202);
  const receipt = await confirmation.json();
  assert.ok(/^[0-9A-Z]{4}-[0-9A-Z]{4}$/.test(receipt.activationCode));
  const panel = page.getByRole("region", { name: /código de activación/i });
  await panel.getByText(receipt.activationCode, { exact: true }).waitFor({ state: "visible" });
  const handoff = await page.getByRole("link", { name: "Continuar en la app" }).getAttribute("href");
  assert.ok(handoff === receipt.activationUrl, "Visible app handoff corresponds to this purchase");

  await page.goto(app);
  await page.getByRole("button", { name: "Activa tu cuenta", exact: true }).click();
  const emailForm = page.getByRole("form", { name: "Activa tu cuenta" });
  await emailForm.locator("input[type=email]").fill(email);
  const checking = postTo("/app/check-activation");
  await emailForm.getByRole("button", { name: "Continuar", exact: true }).click();
  const checked = await checking;
  assert.equal(checked.status(), 200);
  assert.deepEqual(await checked.json(), { status: "eligible", codeAvailable: true });
  const signup = page.getByRole("form", { name: "Crea tu cuenta" });
  for (const [id, value] of Object.entries({
    "activation-first-name": "QA",
    "activation-last-name": "Browser",
    "activation-code": receipt.activationCode,
    "activation-password": password,
    "activation-confirm": password,
  })) {
    await signup.locator(`#${id} input`).fill(value);
  }
  const completing = postTo("/app/complete-manual");
  await signup.getByRole("button", { name: "Crear cuenta", exact: true }).click();
  const completed = await completing;
  assert.equal(completed.status(), 200);
  assert.deepEqual(await completed.json(), { status: "linked" });
  await page.getByRole("heading", { name: "Tu cuenta está lista" }).waitFor({ state: "visible" });

  await page.getByRole("button", { name: "Iniciar sesión", exact: true }).click();
  const emailInput = page.locator("input[type=email]");
  await emailInput.waitFor({ state: "visible" });
  assert.equal(await emailInput.inputValue(), email);
  await page.locator("input[type=password]").fill(password);
  const signingIn = postTo("/api/auth/login");
  await page.getByRole("button", { name: "Ingresar", exact: true }).click();
  assert.equal((await signingIn).status(), 200);
  console.log("PASS: browser checkout displayed the private code and handoff, then app registration and patient sign-in succeeded using local Auth.");
} finally {
  await browser.close();
}
