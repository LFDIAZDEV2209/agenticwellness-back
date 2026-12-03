import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";

function loopback(name) {
  const url = new URL(process.env[name]);
  assert.equal(url.origin, `http://127.0.0.1:${url.port}`, `${name} must point to a local QA fixture`);
  return url.origin;
}

const auth = loopback("COP_CHECKOUT_QA_AUTH");
const web = loopback("COP_CHECKOUT_QA_ORIGIN");
const prefix = "/api/auth/paid-activation/demo";
const paidEmail = `qa-app-activation-${randomUUID()}@example.test`;
const missingEmail = `qa-app-no-payment-${randomUUID()}@example.test`;
const existingEmail = process.env.COP_CHECKOUT_QA_EXISTING ?? "admin@example.test";
assert.match(existingEmail, /@example\.test$/);

async function post(route, data, accessToken) {
  const response = await fetch(auth + prefix + route, {
    method: "POST", headers: {
      "Content-Type": "application/json", Origin: web,
      ...(accessToken ? { Authorization: "Bearer " + accessToken } : {}),
    },
    body: JSON.stringify(data), signal: AbortSignal.timeout(10000),
  });
  const body = await response.json().catch(() => null);
  return { status: response.status, body };
}

const checkActivation = (email) => post("/app/check-activation", { email });
assert.deepEqual(await checkActivation("bad email"), { status: 400, body: { code: "invalid_activation_email" } });
assert.deepEqual(await checkActivation(existingEmail.toUpperCase()), {
  status: 409, body: { code: "activation_already_registered" },
});
assert.deepEqual(await checkActivation(missingEmail), {
  status: 404, body: { code: "activation_paid_membership_not_found" },
});

const available = await post("/checkout/availability", { email: paidEmail });
assert.equal(available.status, 200);
assert.equal(available.body.inUse, false);
assert.ok(available.body.availabilityToken);
const checkoutBody = {
  email: paidEmail, paymentId: randomUUID(), checkoutKey: randomUUID(),
  plan: "monthly", language: "es", trial: false, availabilityToken: available.body.availabilityToken,
};
const checkout = await post("/confirm-public", checkoutBody);
assert.equal(checkout.status, 202);
const code = checkout.body.activationCode;
assert.ok(/^[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$/.test(code), "Short code returned only on confirmation");
assert.ok(Date.parse(checkout.body.activationCodeExpiresAt) > Date.now());
const handoff = new URL(checkout.body.activationUrl);
assert.equal(handoff.origin, web);
assert.equal(handoff.pathname, "/activar-membresia");
assert.ok(handoff.hash.includes("#paymentId=") && handoff.hash.includes("&token="));
const retryCheckout = await post("/confirm-public", checkoutBody);
assert.equal(retryCheckout.status, 202);
assert.ok(retryCheckout.body.activationCode === code, "Same confirmation retry returns the same code");
assert.deepEqual(await checkActivation(`  ${paidEmail.toUpperCase()}  `), {
  status: 200, body: { status: "eligible", codeAvailable: true },
});

const details = { email: paidEmail, firstName: "QA", lastName: "Patient", password: "QaManual!7249" };
assert.deepEqual(await post("/app/complete-manual", { ...details, code: checkout.body.supportReference }), {
  status: 400, body: { code: "invalid_activation_code" },
});
assert.deepEqual(await post("/app/complete-manual", { ...details, code: code.toLowerCase().replace("-", "") }), {
  status: 200, body: { status: "linked" },
});
assert.deepEqual(await post("/app/complete-manual", { ...details, code }), {
  status: 429, body: { code: "activation_rate_limited" },
});
assert.deepEqual(await checkActivation(paidEmail), {
  status: 409, body: { code: "activation_already_registered" },
});
const claimedReceipt = await post("/confirm-public", checkoutBody);
assert.equal(claimedReceipt.status, 202);
assert.equal(claimedReceipt.body.activationCode, undefined);
assert.equal(claimedReceipt.body.activationUrl, undefined);
const login = await fetch(auth + "/api/auth/login", {
  method: "POST", headers: { "Content-Type": "application/json" },
  body: JSON.stringify({ email: paidEmail, password: details.password, application: "app", rememberMe: false }),
  signal: AbortSignal.timeout(10000),
});
assert.equal(login.status, 200);
const { accessToken: manualAccessToken } = await login.json();

const handoffEmail = `qa-app-activation-${randomUUID()}@example.test`;
const handoffPaymentId = randomUUID();
const handoffAvailability = await post("/checkout/availability", { email: handoffEmail });
const handoffReceipt = await post("/confirm-public", {
  ...checkoutBody, email: handoffEmail, paymentId: handoffPaymentId, checkoutKey: randomUUID(),
  availabilityToken: handoffAvailability.body.availabilityToken,
});
assert.equal(handoffReceipt.status, 202);
const invitation = new URLSearchParams(new URL(handoffReceipt.body.activationUrl).hash.slice(1));
const handoffSetup = await post("/app/prepare-account", {
  paymentId: handoffPaymentId, token: invitation.get("token"),
});
assert.equal(handoffSetup.status, 200);
assert.equal(handoffSetup.body.status, "account_setup_required");
assert.deepEqual(await post("/app/complete-account", {
  setupTicket: handoffSetup.body.setupTicket, firstName: "QA", lastName: "Handoff", password: details.password,
}), { status: 200, body: { status: "linked" } });
assert.deepEqual(await checkActivation(handoffEmail), {
  status: 409, body: { code: "activation_already_registered" },
});
console.log("PASS: paid checkout, manual code and native handoff signup, eligibility, bad code, no reuse, and patient login.");

if (process.env.COP_CHECKOUT_QA_MAILPIT) {
  const mailbox = loopback("COP_CHECKOUT_QA_MAILPIT");
  const otherLogin = await fetch(auth + "/api/auth/login", {
    method: "POST", headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ email: handoffEmail, password: details.password, application: "app" }),
    signal: AbortSignal.timeout(10000),
  });
  assert.equal(otherLogin.status, 200);
  const { accessToken: nativeAccessToken } = await otherLogin.json();
  await confirmMailedLink(paidEmail, checkoutBody.paymentId, handoff.hash, manualAccessToken, nativeAccessToken);
  await confirmMailedLink(handoffEmail, handoffPaymentId, new URL(handoffReceipt.body.activationUrl).hash,
    nativeAccessToken, manualAccessToken);
  console.log("PASS: actual SMTP mailbox verification for both checkout paths, wrong session and replay rejected.");

  async function confirmMailedLink(email, paymentId, checkoutHash, mine, other) {
    const staleCheckout = await post("/app/prepare-account", {
      paymentId, token: new URLSearchParams(checkoutHash.slice(1)).get("token"),
    });
    assert.equal(staleCheckout.status, 400);
    const checked = new Set();
    const deadline = Date.now() + 18000;
    while (Date.now() < deadline) {
      const messages = await (await fetch(mailbox + "/api/v1/messages", { signal: AbortSignal.timeout(5000) })).json();
      for (const message of messages.messages ?? []) {
        if (checked.has(message.ID) || !message.To?.some(r => r.Address === email)) continue;
        checked.add(message.ID);
        const item = await (await fetch(mailbox + "/api/v1/message/" + encodeURIComponent(message.ID),
          { signal: AbortSignal.timeout(5000) })).json();
        const link = item.Text?.split(/\s+/).find(word => word.startsWith(web + "/activar-membresia#"));
        if (!link) continue;
        const fragment = new URLSearchParams(new URL(link).hash.slice(1));
        if (fragment.get("paymentId") !== paymentId) continue;
        const prepare = await post("/app/prepare-account", { paymentId, token: fragment.get("token") });
        if (prepare.status === 400) continue; // Mailpit also can hold the previous revision.
        assert.equal(prepare.status, 200);
        assert.equal(prepare.body.status, "sign_in_required");
        const input = { setupTicket: prepare.body.setupTicket };
        assert.equal((await post("/app/redeem", input, other)).status, 400);
        assert.deepEqual(await post("/app/redeem", input, mine), { status: 200, body: { status: "linked" } });
        assert.equal((await post("/app/redeem", input, mine)).status, 400);
        return;
      }
      await new Promise(resolve => setTimeout(resolve, 400));
    }
    assert.fail("A current verification email was not available in the local capture inbox.");
  }
}
