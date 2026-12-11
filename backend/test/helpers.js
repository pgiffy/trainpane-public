// An in-memory Mongo, a fake Authgear (the bearer token is the user's subject) and
// scriptable fakes for Strava and Stripe, so the API and worker run end to end with no
// network.

const crypto = require("crypto");
const mongoose = require("mongoose");
const { MongoMemoryServer } = require("mongodb-memory-server");
const { createApp } = require("../src/app");
const { createSealer } = require("../src/crypto");

let mongo;

async function startDb() {
    mongo = await MongoMemoryServer.create();
    await mongoose.connect(mongo.getUri());
    await Promise.all(Object.values(mongoose.models).map((model) => model.syncIndexes()));
}

async function stopDb() {
    await mongoose.disconnect();
    await mongo.stop();
}

async function clearDb() {
    await Promise.all(Object.values(mongoose.connection.collections).map((c) => c.deleteMany({})));
}

function fakeStrava() {
    const calls = [];
    const strava = {
        calls,
        // Tests overwrite these to script Strava's answers.
        tokenResponse: { access_token: "access-1", refresh_token: "refresh-1", expires_at: 4_000_000_000, athlete: { id: 42, firstname: "Ada", lastname: "Rider" } },
        uploadResponse: { id: 900, activity_id: null, error: null },
        uploadStatus: { id: 900, activity_id: 7777, error: null },
        uploadError: null,
        // Set to a StravaError to have getAthlete refuse, as Strava does once access is revoked.
        athleteError: null,
        authorizeUrl: ({ redirectUri, state }) => `https://strava.test/authorize?redirect_uri=${encodeURIComponent(redirectUri)}&state=${state}`,
        async exchangeCode(code) { calls.push(["exchangeCode", code]); return strava.tokenResponse; },
        async refresh(token) { calls.push(["refresh", token]); return { access_token: "access-2", refresh_token: "refresh-2", expires_at: 4_000_000_000 }; },
        async getAthlete(token) {
            calls.push(["getAthlete", token]);
            if (strava.athleteError) throw strava.athleteError;
            return { id: 42 };
        },
        async deauthorize(token) { calls.push(["deauthorize", token]); return {}; },
        async upload(token, body) {
            calls.push(["upload", token, body]);
            if (strava.uploadError) throw strava.uploadError;
            return strava.uploadResponse;
        },
        async getUpload(token, id) { calls.push(["getUpload", token, id]); return strava.uploadStatus; },
    };
    return strava;
}

/// A scriptable fake Stripe: customers are numbered, and `subscriptions` holds what
/// getSubscription returns by id.
function fakeStripe() {
    const calls = [];
    const stripe = {
        calls,
        subscriptions: {},
        customerCount: 0,
        deleteError: null,
        async createCustomer(params) {
            calls.push(["createCustomer", params]);
            stripe.customerCount += 1;
            return { id: `cus_${stripe.customerCount}` };
        },
        async createCheckoutSession(params) { calls.push(["createCheckoutSession", params]); return { id: "cs_1", url: "https://checkout.stripe.test/cs_1" }; },
        async createPortalSession(params) { calls.push(["createPortalSession", params]); return { url: "https://billing.stripe.test/p_1" }; },
        async getSubscription(id) {
            calls.push(["getSubscription", id]);
            const sub = stripe.subscriptions[id];
            if (!sub) throw Object.assign(new Error("No such subscription"), { status: 404 });
            return sub;
        },
        async deleteCustomer(id) {
            calls.push(["deleteCustomer", id]);
            if (stripe.deleteError) throw stripe.deleteError;
            return { id, deleted: true };
        },
    };
    return stripe;
}

/// Records each webhook request; `status` sets the next answers.
function fakeWebhook() {
    const send = async (url, init) => {
        send.calls.push({ url, ...init, json: JSON.parse(init.body) });
        return new Response("", { status: send.status });
    };
    send.calls = [];
    send.status = 200;
    return send;
}

function makeDeps(overrides = {}) {
    return {
        config: {
            publicUrl: "https://api.trainpane.test",
            appRedirect: "trainpane://strava",
            webOrigins: ["https://trainpane.com"],
            webAccountUrl: "https://trainpane.com/account/",
            stravaAthleteCap: 10,
            strava: { webhookVerifyToken: "verify-me" },
            adminToken: "admin-secret",
            trial: { days: 30, startsAt: null },
            stripe: { secretKey: "sk_test_fake", webhookSecret: "whsec_test", priceId: "price_monthly", returnUrl: "https://trainpane.com/account/" },
        },
        verify: async (token) => {
            if (!token.startsWith("user-")) throw new Error("bad token");
            return { sub: token };
        },
        strava: fakeStrava(),
        stripe: fakeStripe(),
        // DNS for webhooks: every name is public except *.private.test.
        resolveHost: async (host) => [{ address: host.endsWith(".private.test") ? "10.0.0.5" : "93.184.216.34" }],
        webhookFetch: fakeWebhook(),
        sealer: createSealer(crypto.randomBytes(32).toString("base64")),
        ...overrides,
    };
}

function payload(overrides = {}) {
    return {
        workout_id: "0b5c2a8e-1d3f-4c6a-9e7b-2f1a3c4d5e6f",
        source: "trainpane",
        name: "Indoor ride",
        sport_type: "VirtualRide",
        start_date_local: "2026-10-06T07:00:00",
        start_date_utc: "2026-10-06T12:00:00Z",
        elapsed_time: 60,
        moving_time: 60,
        distance: 0,
        trainer: true,
        description: "Recorded by TrainPane.",
        summary: { mode: "biking", avgPowerWatts: 200 },
        samples: [
            { t: 0, speedMps: 8, powerWatts: 200, heartRateBpm: 140, cadenceRpm: 90, inclinePercent: 0, engine: true },
            { t: 60, speedMps: 8, powerWatts: 210, heartRateBpm: 145, cadenceRpm: 92, inclinePercent: 0, engine: true },
        ],
        ...overrides,
    };
}

module.exports = { startDb, stopDb, clearDb, makeDeps, payload, createApp };
