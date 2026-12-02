import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { setTimeout as delay } from "node:timers/promises";

function loopback(name) {
  const url = new URL(process.env[name]);
  assert.equal(url.origin, `http://127.0.0.1:${url.port}`, `${name} must use an isolated loopback fixture`);
  return url.origin;
}

const auth = loopback("COP_CHECKOUT_QA_AUTH");
const web = loopback("COP_CHECKOUT_QA_ORIGIN");
const inbox = loopback("COP_CHECKOUT_QA_MAILPIT");
const email = `checkout-guard-${randomUUID()}@example.test`;
const testPrefix = "/api/auth/paid-activation/demo";

async function post(route, data) {
  const response = await fetch(auth + testPrefix + route, {
    method: "POST", headers: { "Content-Type": "application/json", Origin: web },
    body: JSON.stringify(data), signal: AbortSignal.timeout(20_000),
  });
  const raw = await response.text();
  return { status: response.status, body: raw ? JSON.parse(raw) : undefined };
}

async function waitMail(match, excluded = new Set()) {
  for (let attempt = 0; attempt < 50; attempt++) {
    const { messages } = await fetch(inbox + "/api/v1/messages").then(r => r.json());
    for (const item of messages.filter(x => !excluded.has(x.ID) && x.To.some(to => to.Address === email))) {
      const message = await fetch(`${inbox}/api/v1/message/${item.ID}`).then(r => r.json());
      if (match(message)) return { id: item.ID, ...message };
    }
    await delay(400);
  }
  assert.fail("Expected a checkout email in the isolated inbox");
}

function readFragment(message, path) {
  const url = message.Text.split(/\s+/).find(part => part.startsWith(`${web}/${path}#`));
  assert.ok(url, "Email must link to the local web origin");
  return new URLSearchParams(new URL(url).hash.slice(1));
}

const checkout = () => ({
  paymentId: randomUUID(), checkoutKey: randomUUID(), plan: "monthly", language: "es",
  email, trial: false, memberName: "Comprador Sintético",
});
const first = checkout();
assert.equal((await post("/confirm-public", first)).body.code, "invalid_checkout_verification");
assert.equal((await post("/checkout/start", { email, language: "es" })).status, 202);
const verifyMail = await waitMail(m => m.Text.includes("#checkoutToken="));
const verificationToken = readFragment(verifyMail, "membresia").get("checkoutToken");
assert.ok(verificationToken);
const proof = { verificationToken };
assert.equal((await post("/checkout/status", { verificationToken: "bad-proof" })).status, 400);
assert.deepEqual((await post("/checkout/status", proof)).body, { status: "eligible", email });
const mismatch = await post("/confirm-public", { ...first, ...proof, email: `other-${email}` });
assert.equal(mismatch.body.code, "invalid_checkout_verification");

const contenders = [first, checkout()];
const confirmations = await Promise.all(contenders.map(attempt => post("/confirm-public", { ...attempt, ...proof })));
assert.deepEqual(confirmations.map(result => result.status).sort(), [202, 409]);
const winningAttempt = contenders[confirmations.findIndex(result => result.status === 202)];
const { paymentId } = winningAttempt;
const repeat = await post("/confirm-public", { ...winningAttempt, ...proof });
assert.equal(repeat.status, 202);
assert.equal(repeat.body.paymentId, paymentId);
const differentKey = await post("/confirm-public", { ...winningAttempt, ...proof, checkoutKey: randomUUID() });
assert.equal(differentKey.status, 409);
assert.equal((await post("/checkout/status", proof)).body.status, "activation_pending");

const isWelcome = message => message.Text.includes(`#paymentId=${paymentId}&`);
const original = await waitMail(isWelcome);
await delay(5_100); // Isolated fixture waits for the existing resend cooldown.
assert.equal((await post("/checkout/recover", proof)).status, 202);
const reissued = await waitMail(isWelcome, new Set([original.id]));
const legacyToken = readFragment(original, "activar-membresia").get("token");
const token = readFragment(reissued, "activar-membresia").get("token");
assert.notEqual(token, legacyToken);
const setup = await post("/app/prepare-account", { paymentId, token });
assert.equal(setup.status, 200);
assert.equal((await post("/app/complete-account", {
  setupTicket: setup.body.setupTicket, firstName: "Comprador", lastName: "Sintético", password: "Synthetic-QA9!password",
})).status, 200);

assert.equal((await post("/checkout/status", proof)).body.status, "active_membership");
assert.equal((await post("/confirm-public", { ...checkout(), ...proof })).status, 409);
assert.equal((await post("/checkout/recover", proof)).status, 202);
const recovery = await waitMail(m => m.Text.includes("No necesitas pagar de nuevo"));
assert.ok(recovery.Text.includes("Olvidaste tu contraseña"));

assert.equal((await post("/membership-events", {
  paymentId, checkoutKey: winningAttempt.checkoutKey, kind: "expire", eventId: randomUUID(), expectedRevision: 0,
})).status, 200);
assert.equal((await post("/checkout/status", proof)).body.status, "eligible");
assert.equal((await post("/confirm-public", { ...checkout(), ...proof })).status, 202);
console.log("PASS: verified email, ownership, concurrent duplicates, idempotent replay, pending resend, active account recovery and renewal after expiry.");
