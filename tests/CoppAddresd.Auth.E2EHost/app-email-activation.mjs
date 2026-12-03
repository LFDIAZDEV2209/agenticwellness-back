import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { setTimeout as delay } from "node:timers/promises";

function loopback(name) {
  const url = new URL(process.env[name]);
  assert.equal(url.origin, `http://127.0.0.1:${url.port}`, `${name} must point to a local QA fixture`);
  return url.origin;
}

const auth = loopback("COP_CHECKOUT_QA_AUTH");
const web = loopback("COP_CHECKOUT_QA_ORIGIN");
const inbox = loopback("COP_CHECKOUT_QA_MAILPIT");
const prefix = "/api/auth/paid-activation/demo";
const paidEmail = `qa-app-activation-${randomUUID()}@example.test`;
const missingEmail = `qa-app-no-payment-${randomUUID()}@example.test`;
const existingEmail = process.env.COP_CHECKOUT_QA_EXISTING ?? "admin@example.test";
assert.match(existingEmail, /@example\.test$/);

async function post(route, data) {
  const response = await fetch(auth + prefix + route, {
    method: "POST", headers: { "Content-Type": "application/json", Origin: web },
    body: JSON.stringify(data), signal: AbortSignal.timeout(10000),
  });
  const body = await response.json().catch(() => null);
  return { status: response.status, body };
}

const requestActivation = (email) => post("/app/request-activation", { email });
assert.deepEqual(await requestActivation("bad email"), { status: 400, body: { code: "invalid_activation_email" } });
assert.deepEqual(await requestActivation(existingEmail.toUpperCase()), {
  status: 409, body: { code: "activation_already_registered" },
});
assert.deepEqual(await requestActivation(missingEmail), {
  status: 404, body: { code: "activation_paid_membership_not_found" },
});

const available = await post("/checkout/availability", { email: paidEmail });
assert.equal(available.status, 200);
assert.equal(available.body.inUse, false);
assert.ok(available.body.availabilityToken);
const checkout = await post("/confirm-public", {
  email: paidEmail, paymentId: randomUUID(), checkoutKey: randomUUID(),
  plan: "monthly", language: "es", trial: false, availabilityToken: available.body.availabilityToken,
});
assert.equal(checkout.status, 202);

const accepted = { status: 202, body: { status: "activation_email_requested" } };
assert.deepEqual(await requestActivation(`  ${paidEmail.toUpperCase()}  `), accepted);
assert.deepEqual(await requestActivation(paidEmail), accepted);
assert.deepEqual(await requestActivation(paidEmail.toUpperCase()), {
  status: 429, body: { code: "activation_rate_limited" },
});

const sampleAddresses = new Set([paidEmail, missingEmail]);
let buyerMail;
for (let i = 0; i < 35; i++) {
  const result = await fetch(inbox + "/api/v1/messages", { signal: AbortSignal.timeout(5000) }).then(r => r.json());
  const events = result.messages.filter(m => m.To.some(to => sampleAddresses.has(to.Address.toLowerCase())));
  assert.ok(events.every(m => m.To.every(to => to.Address.toLowerCase() === paidEmail)));
  buyerMail = events[0];
  if (buyerMail) break;
  await delay(400);
}
assert.ok(buyerMail, "The welcome link goes to the original paid recipient");
const message = await fetch(inbox + "/api/v1/message/" + buyerMail.ID, { signal: AbortSignal.timeout(5000) }).then(r => r.json());
assert.match(message.Text, /#paymentId=/);
console.log("PASS: app activation requires a paid, unregistered email and returns no setup proof; delivery, normalization, and rate limiting verified.");
