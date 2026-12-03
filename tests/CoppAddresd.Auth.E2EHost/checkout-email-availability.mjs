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
const prefix = "/api/auth/paid-activation/demo";
const email = `checkout-available-${randomUUID()}@example.test`;
const accountOnly = process.env.COP_CHECKOUT_QA_EXISTING ?? "admin@example.test";
assert.match(accountOnly, /@example\.test$/);

async function post(route, data, origin = web) {
  const response = await fetch(auth + prefix + route, {
    method: "POST", headers: { "Content-Type": "application/json", Origin: origin },
    body: JSON.stringify(data), signal: AbortSignal.timeout(15000),
  });
  const raw = await response.text();
  return { status: response.status, body: raw ? JSON.parse(raw) : undefined };
}

async function buyerMail() {
  const { messages } = await fetch(`${inbox}/api/v1/messages`, { signal: AbortSignal.timeout(5000) }).then(r => r.json());
  return messages.filter(m => m.To.some(recipient => recipient.Address === email));
}

const availability = value => post("/checkout/availability", { email: value });
assert.equal((await post("/checkout/availability", { email }, "https://other.example.test")).status, 404);
assert.equal((await availability("not-an-email")).status, 400);
assert.deepEqual(await availability(accountOnly.toUpperCase()), { status: 200, body: { inUse: true } });

const unused = await availability(email);
assert.equal(unused.status, 200);
assert.equal(unused.body.inUse, false);
assert.deepEqual(Object.keys(unused.body).sort(), ["availabilityToken", "inUse"]);
const { availabilityToken } = unused.body;
assert.ok(availabilityToken);
assert.equal((await buyerMail()).length, 0, "Availability does not send email");

// Eligibility for a simulated purchase must not grant verified-email status or recovery.
assert.equal((await post("/checkout/status", { verificationToken: availabilityToken })).status, 400);
assert.equal((await post("/checkout/recover", { verificationToken: availabilityToken })).status, 400);
const attempt = () => ({ paymentId: randomUUID(), checkoutKey: randomUUID(), plan: "monthly",
  language: "es", email, trial: false, availabilityToken });
const mismatch = await post("/confirm-public", { ...attempt(), email: `other-${email}` });
assert.deepEqual(mismatch, { status: 400, body: { code: "invalid_checkout_availability" } });

const contenders = [attempt(), attempt()];
const results = await Promise.all(contenders.map(data => post("/confirm-public", data)));
assert.deepEqual(results.map(result => result.status).sort(), [202, 409]);
assert.equal(results.find(result => result.status === 409).body.code, "checkout_email_in_use");
const winner = results.findIndex(result => result.status === 202);
const receipt = results[winner].body;
assert.match(receipt.supportReference, /^AW-[0-9]{6,19}$/);
assert.equal((await post("/confirm-public", contenders[winner])).body.supportReference, receipt.supportReference);

assert.deepEqual(await availability(email), { status: 200, body: { inUse: true } },
  "A pending membership returns exactly the same response as an existing account");
let mail;
for (let i = 0; i < 50; i++) {
  const messages = await buyerMail();
  if (messages.length) {
    assert.equal(messages.length, 1);
    mail = await fetch(`${inbox}/api/v1/message/${messages[0].ID}`, { signal: AbortSignal.timeout(5000) }).then(r => r.json());
    break;
  }
  await delay(400);
}
assert.ok(mail?.Text.includes(`#paymentId=${receipt.paymentId}&`), "Expected one welcome email for the recorded payment");
console.log("PASS: silent availability, identical account/pending response, scope isolation, one concurrent purchase, and one welcome email.");
