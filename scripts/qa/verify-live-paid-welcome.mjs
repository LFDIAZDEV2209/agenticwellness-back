import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { setTimeout as delay } from "node:timers/promises";

// Auth en Production, PostgreSQL de prueba y SMTP con captura locales.
// No acepta URLs de servicios reales ni permite escribir en un buzón real.
function loopback(name) {
  const value = new URL(process.env[name]);
  assert.equal(value.protocol, "http:");
  assert.equal(value.hostname, "127.0.0.1");
  assert.equal(value.pathname, "/");
  assert.equal(value.username + value.password + value.search + value.hash, "");
  return value.origin;
}

const auth = loopback("PAID_WELCOME_E2E_AUTH");
const inbox = loopback("PAID_WELCOME_E2E_INBOX");
const otherReplica = loopback("PAID_WELCOME_E2E_SECOND_AUTH");
const key = process.env.PAID_WELCOME_E2E_CHECKOUT_CODE;
assert.match(key, /^[A-Za-z0-9_-]{43}$/);
const allowAll = process.env.PAID_WELCOME_E2E_ALLOW_ALL === "true";
const recipient = allowAll ? "other-production-e2e@example.test" : "paid-production-e2e@example.test";
const path = "/api/auth/paid-activation/demo";
const welcomeOrigin = "https://paid-welcome.example.test";
const post = (base, suffix, data, accessCode) => fetch(base + path + suffix, {
  method: "POST",
  headers: {
    "Content-Type": "application/json",
    ...(accessCode ? { "X-Wellness-Checkout-Test": accessCode } : {}),
  },
  body: JSON.stringify(data),
});

const checkout = {
  paymentId: randomUUID(), checkoutKey: randomUUID(), email: recipient,
  plan: "monthly", language: "es", trial: false,
};
const noCode = { ...checkout, paymentId: randomUUID() };
assert.equal((await post(auth, "/confirm", noCode)).status, 404);
assert.equal((await fetch(auth + path + "/receipt/" + noCode.paymentId)).status, 404);
const wrongCode = key.replace(/^./, key[0] === "A" ? "B" : "A");
assert.equal((await post(auth, "/confirm", noCode, wrongCode)).status, 404);

const invalidAddress = { ...checkout, paymentId: randomUUID(), email: "not-an-email" };
assert.equal((await post(auth, "/confirm", invalidAddress, key)).status, 400);
assert.equal((await fetch(auth + path + "/receipt/" + invalidAddress.paymentId)).status, 404);
const noCheckoutKey = { ...checkout, paymentId: randomUUID(), checkoutKey: null };
assert.equal((await post(auth, "/confirm", noCheckoutKey, key)).status, 400);

const confirmed = await post(auth, "/confirm", checkout, key);
assert.equal(confirmed.status, 202, allowAll
  ? "Private Production checkout with allow-all enabled must accept an address outside the configured list"
  : "Production with explicit configuration must accept the authorized mock checkout");
assert.equal((await confirmed.json()).paymentId, checkout.paymentId);
assert.equal((await post(auth, "/confirm", checkout, key)).status, 202);

if (!allowAll) {
  const notAllowed = { ...checkout, paymentId: randomUUID(), email: "no-welcome@example.test" };
  assert.equal((await post(auth, "/confirm", notAllowed, key)).status, 403);
  assert.equal((await fetch(auth + path + "/receipt/" + notAllowed.paymentId)).status, 404);
}

let mail = null;
const deadline = Date.now() + 10000;
while (!mail && Date.now() < deadline) {
  const result = await fetch(inbox + "/api/v1/messages").then((r) => r.json());
  for (const row of result.messages.filter((r) => r.To.some((t) => t.Address === recipient))) {
    const value = await fetch(inbox + "/api/v1/message/" + row.ID).then((r) => r.json());
    if (value.Text?.includes("#paymentId=" + checkout.paymentId + "&")) {
      mail = value;
      break;
    }
  }
  if (!mail) await delay(200);
}
assert.ok(mail, "The welcome email must reach the local inbox over SMTP");
assert.match(mail.Subject, /Agentic Wellness/);
assert.match(mail.Text, /Abrir la app/i);
const link = new URL(mail.Text.match(/https:\/\/\S+\/activar-membresia#paymentId=\S+/)?.[0]);
assert.equal(link.origin, welcomeOrigin);
assert.equal(link.pathname, "/activar-membresia");
assert.equal(link.search, "");
const token = new URLSearchParams(link.hash.slice(1)).get("token");
assert.ok(token);
assert.ok(!mail.Text.includes(key));

// Otra instancia con el mismo secreto de claves puede validar el enlace.
// El catálogo local se configura con códigos explícitos solo para esta prueba.
const setup = await post(otherReplica, "/app/prepare", { paymentId: checkout.paymentId, token });
assert.equal(setup.status, 200);
const body = await setup.json();
assert.equal(body.email, recipient);
assert.equal(body.status, "setup_required");
assert.equal(body.documents.length, 2);
console.log("PASS Production: puerta privada, " + (allowAll ? "cualquier correo válido" : "destinatario exacto")
  + ", idempotencia, SMTP y enlace verificable en otra réplica.");
