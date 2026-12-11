// The rate budget and the Strava client on their own, with no database.

const test = require("node:test");
const assert = require("node:assert/strict");
const { createRateBudget } = require("../src/rateLimit");
const { createStravaClient } = require("../src/strava");

function clientAnswering(status, headers, now) {
    const budget = createRateBudget({ now });
    const fetchImpl = async () => new Response(JSON.stringify({ message: "Rate Limit Exceeded" }), { status, headers });
    return createStravaClient({ clientId: "1", clientSecret: "s", fetchImpl, budget });
}

test("a 429 holds off until the 15-minute window resets, even below the usage margin", async () => {
    let t = Date.parse("2026-10-12T18:05:00Z");
    // Strava's read limit is separate, so the overall usage can look fine.
    const client = clientAnswering(429, { "X-RateLimit-Limit": "400,4000", "X-RateLimit-Usage": "120,1000" }, () => t);
    await assert.rejects(client.getUpload("token", 1), (error) => error.rateLimited);
    assert.equal(client.rateLimitWaitMs(), 10 * 60 * 1000, "until 18:15");
    t = Date.parse("2026-10-12T18:15:00Z");
    assert.equal(client.rateLimitWaitMs(), 0);
});

test("a 429 with no limit headers still holds off for the window", async () => {
    const t = Date.parse("2026-10-12T18:14:00Z");
    const client = clientAnswering(429, {}, () => t);
    await assert.rejects(client.getUpload("token", 1));
    assert.equal(client.rateLimitWaitMs(), 60 * 1000);
});

test("a 429 on a spent daily limit holds off until midnight UTC", async () => {
    const t = Date.parse("2026-10-12T18:05:00Z");
    const client = clientAnswering(429, { "X-RateLimit-Limit": "400,4000", "X-RateLimit-Usage": "40,4000" }, () => t);
    await assert.rejects(client.getUpload("token", 1));
    assert.equal(client.rateLimitWaitMs(), Date.parse("2026-10-13T00:00:00Z") - t);
});

test("other errors don't pause anything", async () => {
    const t = Date.parse("2026-10-12T18:05:00Z");
    const client = clientAnswering(500, { "X-RateLimit-Limit": "400,4000", "X-RateLimit-Usage": "40,1000" }, () => t);
    await assert.rejects(client.getUpload("token", 1));
    assert.equal(client.rateLimitWaitMs(), 0);
});
