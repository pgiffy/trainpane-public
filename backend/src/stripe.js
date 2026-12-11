// Stripe's API and webhook signatures. Everything that talks to api.stripe.com is here, so
// the billing routes take this as a dependency and tests swap in a fake. Plain form posts
// rather than Stripe's SDK, like the Strava client.

const crypto = require("crypto");

const API = "https://api.stripe.com/v1";
/// How old a webhook's signed timestamp may be, in seconds (Stripe's own default).
const SIGNATURE_TOLERANCE = 300;

/// A non-2xx answer from Stripe.
class StripeError extends Error {
    constructor(status, body) {
        super(body?.error?.message || `Stripe answered ${status}`);
        this.status = status;
        this.code = body?.error?.code;
    }
}

/// Stripe's form encoding for nested parameters: `{ a: { b: [1] } }` → `a[b][0]=1`.
function formEncode(params) {
    const pairs = [];
    const add = (key, value) => {
        if (value === undefined || value === null) return;
        if (Array.isArray(value)) value.forEach((item, i) => add(`${key}[${i}]`, item));
        else if (typeof value === "object") Object.entries(value).forEach(([k, v]) => add(`${key}[${k}]`, v));
        else pairs.push([key, String(value)]);
    };
    Object.entries(params).forEach(([key, value]) => add(key, value));
    return new URLSearchParams(pairs).toString();
}

async function parse(response) {
    const text = await response.text();
    let body = null;
    try { body = text ? JSON.parse(text) : null; } catch { body = { error: { message: text } }; }
    if (!response.ok) throw new StripeError(response.status, body);
    return body;
}

function createStripeClient({ secretKey, fetchImpl = fetch }) {
    const call = (method, path, params, idempotencyKey) => fetchImpl(`${API}${path}`, {
        method,
        headers: {
            Authorization: `Bearer ${secretKey}`,
            "Content-Type": "application/x-www-form-urlencoded",
            ...(idempotencyKey ? { "Idempotency-Key": idempotencyKey } : {}),
        },
        body: params ? formEncode(params) : undefined,
    }).then(parse);

    return {
        /// One Stripe customer per TrainPane account. The idempotency key makes a retried
        /// request (a double click, a dropped connection) return the same customer.
        createCustomer({ userId }) {
            return call("POST", "/customers", { metadata: { userId } }, `customer-${userId}`);
        },
        /// Returns the session; send the customer to its `url`.
        createCheckoutSession(params) {
            return call("POST", "/checkout/sessions", params);
        },
        /// Returns the session; send the customer to its `url`.
        createPortalSession({ customer, returnUrl }) {
            return call("POST", "/billing_portal/sessions", { customer, return_url: returnUrl });
        },
        getSubscription(id) {
            return call("GET", `/subscriptions/${encodeURIComponent(id)}`);
        },
        /// Deleting a customer also cancels their subscriptions at once.
        deleteCustomer(id) {
            return call("DELETE", `/customers/${encodeURIComponent(id)}`);
        },
    };
}

/// Checks a webhook's `Stripe-Signature` header against the endpoint's signing secret and
/// returns the parsed event, or throws. `rawBody` must be the exact bytes Stripe sent.
/// Every `v1` signature is tried, since a rolled secret signs with old and new for a while.
function verifyWebhook(rawBody, header, secret, nowSeconds = Math.floor(Date.now() / 1000)) {
    const parts = String(header || "").split(",").map((part) => part.split("="));
    const timestamp = Number(parts.find(([k]) => k === "t")?.[1]);
    const signatures = parts.filter(([k]) => k === "v1").map(([, v]) => v);
    if (!Number.isFinite(timestamp) || signatures.length === 0) throw new Error("No Stripe signature");
    if (Math.abs(nowSeconds - timestamp) > SIGNATURE_TOLERANCE) throw new Error("Stripe signature is too old");
    const expected = crypto.createHmac("sha256", secret).update(`${timestamp}.`).update(rawBody).digest();
    const matches = signatures.some((signature) => {
        const given = Buffer.from(signature, "hex");
        return given.length === expected.length && crypto.timingSafeEqual(given, expected);
    });
    if (!matches) throw new Error("Stripe signature doesn't match");
    return JSON.parse(rawBody.toString("utf8"));
}

module.exports = { createStripeClient, verifyWebhook, formEncode, StripeError };
