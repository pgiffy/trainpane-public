const { test, before, after, beforeEach } = require("node:test");
const assert = require("node:assert/strict");
const crypto = require("crypto");
const request = require("supertest");
const User = require("../src/models/User");
const { entitlement, subscriptionIdOf } = require("../src/billing");
const { verifyWebhook, formEncode } = require("../src/stripe");
const { startDb, stopDb, clearDb, makeDeps, createApp } = require("./helpers");

const DAY = 24 * 60 * 60 * 1000;

let deps;
let app;
let clock;

before(startDb);
after(stopDb);
beforeEach(async () => {
    await clearDb();
    clock = Date.parse("2026-11-06T12:00:00Z");
    deps = makeDeps({ now: () => clock });
    app = createApp(deps);
});

const as = (sub) => ({ Authorization: `Bearer ${sub}` });

/// A webhook request signed the way Stripe signs them.
function sendEvent(event, { secret = "whsec_test", at = clock } = {}) {
    const body = JSON.stringify(event);
    const t = Math.floor(at / 1000);
    const v1 = crypto.createHmac("sha256", secret).update(`${t}.${body}`).digest("hex");
    return request(app)
        .post("/api/stripe/webhook")
        .set("Content-Type", "application/json")
        .set("Stripe-Signature", `t=${t},v1=${v1}`)
        .send(body);
}

function subscription(id, customer, status, extra = {}) {
    return {
        id,
        customer,
        status,
        cancel_at_period_end: false,
        items: { data: [{ price: { id: "price_monthly" }, current_period_end: Math.floor((clock + 30 * DAY) / 1000) }] },
        ...extra,
    };
}

/// Signs up `sub`, opens Checkout so the account gets a Stripe customer, and returns it.
async function withCustomer(sub) {
    await request(app).get("/api/me").set(as(sub)).expect(200);
    await request(app).post("/api/billing/checkout").set(as(sub)).expect(200);
    return User.findOne({ authgearId: sub });
}

test("a new account is trialing for 30 days, then expired", async () => {
    const { body } = await request(app).get("/api/me").set(as("user-a")).expect(200);
    assert.equal(body.user.billing.status, "trialing");
    const user = await User.findOne({ authgearId: "user-a" });
    const ends = new Date(body.user.billing.trialEndsAt).getTime();
    assert.equal(ends, user.createdAt.getTime() + 30 * DAY);
    assert.equal(body.user.billing.canSubscribe, true);
    assert.equal(body.user.billing.canManageBilling, false);

    clock = ends + 1;
    const later = await request(app).get("/api/me").set(as("user-a")).expect(200);
    assert.equal(later.body.user.billing.status, "expired");
});

test("accounts from before the launch get their 30 days from the launch", () => {
    const launch = new Date("2026-12-01T00:00:00Z");
    const config = { trial: { days: 30, startsAt: launch }, stripe: null };
    const old = { createdAt: new Date("2026-10-10T00:00:00Z") };
    assert.equal(entitlement(old, config, launch.getTime()).trialEndsAt.getTime(), launch.getTime() + 30 * DAY);
    const fresh = { createdAt: new Date("2026-12-05T00:00:00Z") };
    assert.equal(entitlement(fresh, config, launch.getTime()).trialEndsAt.getTime(), fresh.createdAt.getTime() + 30 * DAY);
    const extended = { createdAt: old.createdAt, trialEndsAt: new Date("2030-01-01T00:00:00Z") };
    assert.equal(entitlement(extended, config, launch.getTime()).status, "trialing", "a trial end set by hand wins");
    assert.equal(entitlement(old, config, launch.getTime()).canSubscribe, false, "no Stripe, nothing to subscribe to");
});

test("an account in FREE_ACCOUNTS never needs to pay", () => {
    const config = { trial: { days: 30, startsAt: null }, stripe: {}, freeAccounts: new Set(["owner", "friend"]) };
    const long = new Date("2026-01-01T00:00:00Z");
    const now = new Date("2027-06-01T00:00:00Z").getTime();
    const owner = entitlement({ authgearId: "owner", createdAt: long }, config, now);
    assert.equal(owner.status, "active");
    assert.equal(owner.free, true);
    assert.equal(owner.canSubscribe, false);
    assert.equal(entitlement({ authgearId: "someone", createdAt: long }, config, now).status, "expired");
});

test("Checkout makes one customer per account and asks for the monthly price", async () => {
    await request(app).post("/api/billing/checkout").expect(401);
    const first = await request(app).post("/api/billing/checkout").set(as("user-a")).expect(200);
    assert.equal(first.body.url, "https://checkout.stripe.test/cs_1");
    await request(app).post("/api/billing/checkout").set(as("user-a")).expect(200);

    const creates = deps.stripe.calls.filter(([name]) => name === "createCustomer");
    assert.equal(creates.length, 1, "the second click reuses the customer");
    const user = await User.findOne({ authgearId: "user-a" });
    assert.equal(user.stripeCustomerId, "cus_1");

    const [, session] = deps.stripe.calls.find(([name]) => name === "createCheckoutSession");
    assert.equal(session.mode, "subscription");
    assert.equal(session.customer, "cus_1");
    assert.deepEqual(session.line_items, [{ price: "price_monthly", quantity: 1 }]);
    assert.equal(session.subscription_data.metadata.userId, String(user._id));
    assert.equal(session.subscription_data.billing_mode.type, "flexible");
    assert.equal(session.managed_payments.enabled, true);
    assert.equal(session.success_url, "https://trainpane.com/account/?billing=success");
});

test("a paid account can't open Checkout again, and the portal needs a customer", async () => {
    await request(app).post("/api/billing/portal").set(as("user-b")).expect(409);
    const user = await withCustomer("user-a");
    deps.stripe.subscriptions.sub_1 = subscription("sub_1", user.stripeCustomerId, "active");
    await sendEvent({ id: "evt_1", type: "customer.subscription.created", data: { object: { id: "sub_1" } } }).expect(200);

    await request(app).post("/api/billing/checkout").set(as("user-a")).expect(409);
    const portal = await request(app).post("/api/billing/portal").set(as("user-a")).expect(200);
    assert.equal(portal.body.url, "https://billing.stripe.test/p_1");
});

test("webhooks sync the subscription from Stripe, whatever the event carried", async () => {
    const user = await withCustomer("user-a");
    deps.stripe.subscriptions.sub_1 = subscription("sub_1", user.stripeCustomerId, "active");
    // The event's own copy is stale on purpose: Stripe's answer is what's saved.
    await sendEvent({ id: "evt_1", type: "checkout.session.completed", data: { object: { mode: "subscription", subscription: "sub_1", status: "incomplete" } } }).expect(200);

    let me = await request(app).get("/api/me").set(as("user-a")).expect(200);
    assert.equal(me.body.user.billing.status, "active");
    assert.equal(me.body.user.billing.canSubscribe, false);
    assert.equal(new Date(me.body.user.billing.renewsAt).getTime(), Math.floor((clock + 30 * DAY) / 1000) * 1000);

    // Card failing: still has access while Stripe retries.
    deps.stripe.subscriptions.sub_1 = subscription("sub_1", user.stripeCustomerId, "past_due");
    await sendEvent({ id: "evt_2", type: "invoice.payment_failed", data: { object: { parent: { subscription_details: { subscription: "sub_1" } } } } }).expect(200);
    me = await request(app).get("/api/me").set(as("user-a")).expect(200);
    assert.equal(me.body.user.billing.status, "past_due");

    // Cancelled after the trial ran out: expired, and can subscribe again.
    clock += 60 * DAY;
    deps.stripe.subscriptions.sub_1 = subscription("sub_1", user.stripeCustomerId, "canceled");
    await sendEvent({ id: "evt_3", type: "customer.subscription.deleted", data: { object: { id: "sub_1" } } }).expect(200);
    me = await request(app).get("/api/me").set(as("user-a")).expect(200);
    assert.equal(me.body.user.billing.status, "expired");
    assert.equal(me.body.user.billing.canSubscribe, true);
});

test("a late event about an old subscription doesn't replace the paid one", async () => {
    const user = await withCustomer("user-a");
    deps.stripe.subscriptions.sub_new = subscription("sub_new", user.stripeCustomerId, "active");
    deps.stripe.subscriptions.sub_old = subscription("sub_old", user.stripeCustomerId, "canceled");
    await sendEvent({ id: "evt_1", type: "customer.subscription.created", data: { object: { id: "sub_new" } } }).expect(200);
    await sendEvent({ id: "evt_2", type: "customer.subscription.deleted", data: { object: { id: "sub_old" } } }).expect(200);
    const saved = await User.findById(user._id);
    assert.equal(saved.subscription.id, "sub_new");
    assert.equal(saved.subscription.status, "active");
});

test("the webhook refuses bad signatures and ignores events it doesn't use", async () => {
    const event = { id: "evt_1", type: "customer.subscription.updated", data: { object: { id: "sub_1" } } };
    await sendEvent(event, { secret: "whsec_wrong" }).expect(400);
    await sendEvent(event, { at: clock - 10 * 60 * 1000 }).expect(400);
    await request(app).post("/api/stripe/webhook").set("Content-Type", "application/json").send(JSON.stringify(event)).expect(400);
    await sendEvent({ id: "evt_2", type: "charge.refunded", data: { object: {} } }).expect(200);
    assert.equal(deps.stripe.calls.filter(([name]) => name === "getSubscription").length, 0);

    // Stripe answers with an error: 500, so Stripe tries again later.
    await sendEvent(event).expect(500);
    // An unknown customer is logged and acknowledged.
    deps.stripe.subscriptions.sub_1 = subscription("sub_1", "cus_unknown", "active");
    await sendEvent(event).expect(200);
});

test("deleting the account deletes the Stripe customer first", async () => {
    const user = await withCustomer("user-a");
    deps.stripe.deleteError = Object.assign(new Error("Stripe is down"), { status: 500 });
    await request(app).delete("/api/me").set(as("user-a")).expect(500);
    assert.ok(await User.findById(user._id), "kept, so it can't be charged without an account");

    deps.stripe.deleteError = Object.assign(new Error("No such customer"), { status: 404 });
    await request(app).delete("/api/me").set(as("user-a")).expect(204);
    assert.equal(await User.findById(user._id), null);
    assert.deepEqual(deps.stripe.calls.filter(([name]) => name === "deleteCustomer").map(([, id]) => id), ["cus_1", "cus_1"]);
});

test("without Stripe configured there are no billing routes", async () => {
    const off = createApp(makeDeps({ now: () => clock, config: { ...deps.config, stripe: null } }));
    await request(off).post("/api/billing/checkout").set(as("user-a")).expect(404);
    await request(off).post("/api/stripe/webhook").send("{}").expect(404);
    const { body } = await request(off).get("/api/me").set(as("user-a")).expect(200);
    assert.equal(body.user.billing.status, "trialing");
    assert.equal(body.user.billing.canSubscribe, false);
});

test("signature checks and form encoding match Stripe's rules", () => {
    const body = Buffer.from('{"id":"evt_1"}');
    const sign = (secret, t) => crypto.createHmac("sha256", secret).update(`${t}.${body}`).digest("hex");
    // A rolled secret: the header carries old and new signatures, either may match.
    const header = `t=1000,v1=${sign("whsec_old", 1000)},v1=${sign("whsec_new", 1000)},v0=ignored`;
    assert.equal(verifyWebhook(body, header, "whsec_new", 1000).id, "evt_1");
    assert.throws(() => verifyWebhook(body, `t=1000,v0=${sign("whsec_new", 1000)}`, "whsec_new", 1000), /No Stripe signature/);
    assert.throws(() => verifyWebhook(body, header, "whsec_new", 2000), /too old/);

    assert.equal(
        decodeURIComponent(formEncode({ mode: "subscription", line_items: [{ price: "p", quantity: 1 }], a: { b: { c: true } }, skip: null })),
        "mode=subscription&line_items[0][price]=p&line_items[0][quantity]=1&a[b][c]=true"
    );
    assert.equal(subscriptionIdOf({ type: "invoice.paid", data: { object: { subscription: "sub_old_api" } } }), "sub_old_api");
    assert.equal(subscriptionIdOf({ type: "checkout.session.completed", data: { object: { mode: "payment" } } }), null);
});
