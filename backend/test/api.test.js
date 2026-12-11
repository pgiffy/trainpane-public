const { test, before, after, beforeEach } = require("node:test");
const assert = require("node:assert/strict");
const crypto = require("crypto");
const request = require("supertest");
const User = require("../src/models/User");
const WorkoutJob = require("../src/models/WorkoutJob");
const BetaSignup = require("../src/models/BetaSignup");
const CrashReport = require("../src/models/CrashReport");
const TerritoryBoard = require("../src/models/TerritoryBoard");
const DeviceReport = require("../src/models/DeviceReport");
const UsageBatch = require("../src/models/UsageBatch");
const { summarizeHardware, saveWeeklySummary } = require("../src/hardware");
const { createWorker } = require("../src/worker");
const { createSealer } = require("../src/crypto");
const { createRateBudget } = require("../src/rateLimit");
const { createStravaClient, StravaError } = require("../src/strava");
const { startDb, stopDb, clearDb, makeDeps, payload, createApp } = require("./helpers");

let deps;
let app;
let clock;

before(startDb);
after(stopDb);
beforeEach(async () => {
    await clearDb();
    clock = Date.parse("2026-10-06T12:00:00Z");
    deps = makeDeps({ now: () => clock });
    app = createApp(deps);
});

const as = (sub) => ({ Authorization: `Bearer ${sub}` });

/// Runs the Strava connect flow for `sub` and returns the callback's redirect.
async function connectStrava(sub, query = { scope: "read,activity:write" }) {
    const { body } = await request(app).post("/api/strava/connect").set(as(sub)).expect(200);
    const state = new URL(body.url).searchParams.get("state");
    const res = await request(app).get("/api/strava/callback").query({ state, code: "the-code", ...query });
    assert.equal(res.status, 302);
    return new URL(res.headers.location);
}

test("rejects requests without a valid token", async () => {
    await request(app).get("/api/me").expect(401);
    await request(app).get("/api/me").set(as("not-a-user-token")).expect(401);
});

test("creates the account on first use", async () => {
    const { body } = await request(app).get("/api/me").set(as("user-a")).expect(200);
    assert.equal(body.user.strava.connected, false);
    assert.equal(await User.countDocuments(), 1);
});

test("stores the FTP from the app's last FTP test", async () => {
    const before = await request(app).get("/api/me").set(as("user-a")).expect(200);
    assert.equal(before.body.user.ftp, null, "no FTP before the first test");

    for (const body of [{ watts: 233.5, test: "ramp" }, { watts: 10, test: "ramp" }, { watts: 250, test: "sprint" }, {}]) {
        await request(app).put("/api/me/ftp").set(as("user-a")).send(body).expect(400);
    }
    const saved = await request(app).put("/api/me/ftp").set(as("user-a")).send({ watts: 233, test: "ramp" }).expect(200);
    assert.equal(saved.body.user.ftp.watts, 233);
    assert.equal(saved.body.user.ftp.test, "ramp");
    assert.ok(saved.body.user.ftp.measuredAt);

    await request(app).put("/api/me/ftp").set(as("user-a")).send({ watts: 241, test: "twentyMinute" }).expect(200);
    const after = await request(app).get("/api/me").set(as("user-a")).expect(200);
    assert.deepEqual([after.body.user.ftp.watts, after.body.user.ftp.test], [241, "twentyMinute"], "a new test replaces the last");
    await request(app).put("/api/me/ftp").send({ watts: 241, test: "ramp" }).expect(401);
});

test("ingest validates, stores and is idempotent on workout_id", async () => {
    await connectStrava("user-a");
    const bad = await request(app).post("/api/workouts").set(as("user-a")).send(payload({ workout_id: "x" })).expect(400);
    assert.match(bad.body.message, /workout_id/);
    await request(app).post("/api/workouts").set(as("user-a")).send(payload({ sport_type: "Swim" })).expect(400);

    const first = await request(app).post("/api/workouts").set(as("user-a")).send(payload()).expect(201);
    assert.equal(first.body.job.status, "approved", "confirmed in the app, so queued for upload");
    assert.equal(first.body.job.sampleCount, 2);
    const again = await request(app).post("/api/workouts").set(as("user-a")).send(payload()).expect(200);
    assert.equal(again.body.duplicate, true);
    assert.equal(again.body.job.id, first.body.job.id);
    assert.equal(await WorkoutJob.countDocuments(), 1);

    // The same workout id from another account is that account's own workout.
    deps.strava.tokenResponse = { ...deps.strava.tokenResponse, athlete: { id: 43, firstname: "Bo", lastname: "Runner" } };
    await connectStrava("user-b");
    await request(app).post("/api/workouts").set(as("user-b")).send(payload()).expect(201);
});

test("one account cannot see or act on another's workouts", async () => {
    await connectStrava("user-a");
    const { body } = await request(app).post("/api/workouts").set(as("user-a")).send(payload()).expect(201);
    await request(app).get(`/api/workouts/${body.job.id}`).set(as("user-b")).expect(404);
    await request(app).delete(`/api/workouts/${body.job.id}`).set(as("user-b")).expect(404);
    const list = await request(app).get("/api/workouts").set(as("user-b")).expect(200);
    assert.equal(list.body.jobs.length, 0);
});

test("connecting Strava stores sealed tokens and reports back to the app", async () => {
    const back = await connectStrava("user-a");
    assert.equal(back.protocol, "trainpane:");
    assert.equal(back.searchParams.get("status"), "connected");

    const { body } = await request(app).get("/api/me").set(as("user-a")).expect(200);
    assert.deepEqual([body.user.strava.connected, body.user.strava.athleteId, body.user.strava.athleteName], [true, 42, "Ada Rider"]);
    assert.equal(JSON.stringify(body).includes("access-1"), false, "tokens never leave the API");

    const stored = await User.findOne({ authgearId: "user-a" });
    assert.notEqual(stored.strava.accessToken, "access-1", "stored sealed");
    assert.equal(deps.sealer.open(stored.strava.accessToken), "access-1");
});

test("the connect callback refuses a missing scope, a reused state and a taken athlete", async () => {
    assert.equal((await connectStrava("user-a", { scope: "read" })).searchParams.get("status"), "missing_scope");

    const res = await request(app).get("/api/strava/callback").query({ state: "never-issued", code: "c", scope: "activity:write" });
    assert.equal(new URL(res.headers.location).searchParams.get("status"), "expired");

    assert.equal((await connectStrava("user-a")).searchParams.get("status"), "connected");
    assert.equal((await connectStrava("user-b")).searchParams.get("status"), "athlete_in_use");
});

test("a push needs Strava or a webhook", async () => {
    const refused = await request(app).post("/api/workouts").set(as("user-a")).send(payload()).expect(409);
    assert.match(refused.body.message, /Connect Strava or set up a webhook/);
    assert.equal(await WorkoutJob.countDocuments(), 0);
});

test("the worker uploads an approved workout and records the activity", async () => {
    await connectStrava("user-a");
    const { body } = await request(app).post("/api/workouts").set(as("user-a")).send(payload()).expect(201);
    const worker = createWorker(deps);

    assert.equal(await worker.tick(), true);
    let job = await WorkoutJob.findById(body.job.id);
    assert.equal(job.status, "processing");
    const [, token, upload] = deps.strava.calls.find(([name]) => name === "upload");
    assert.equal(token, "access-1");
    assert.equal(upload.externalId, `trainpane-${payload().workout_id}`);
    assert.equal(upload.sportType, "VirtualRide");
    assert.match(upload.tcx, /<Watts>210<\/Watts>/);

    assert.equal(await worker.tick(), false, "polls only after its interval");
    clock += 5000;
    assert.equal(await worker.tick(), true);
    job = await WorkoutJob.findById(body.job.id);
    assert.equal(job.status, "complete");
    assert.equal(job.stravaActivityId, 7777);

    const view = await request(app).get(`/api/workouts/${body.job.id}`).set(as("user-a")).expect(200);
    assert.equal(view.body.job.stravaActivityUrl, "https://www.strava.com/activities/7777");
});

test("the worker waits out a rate limit and fails on a Strava rejection", async () => {
    await connectStrava("user-a");
    const { body } = await request(app).post("/api/workouts").set(as("user-a")).send(payload()).expect(201);
    const worker = createWorker(deps);

    deps.strava.uploadError = Object.assign(new Error("Rate Limit Exceeded"), { rateLimited: true });
    await worker.tick();
    let job = await WorkoutJob.findById(body.job.id);
    assert.equal(job.status, "approved");
    assert.ok(job.nextAttemptAt.getTime() >= clock + 15 * 60 * 1000);
    assert.equal(await worker.tick(), false);

    clock += 16 * 60 * 1000;
    deps.strava.uploadError = null;
    deps.strava.uploadResponse = { id: 901, activity_id: null, error: "duplicate of activity 123" };
    await worker.tick();
    job = await WorkoutJob.findById(body.job.id);
    assert.equal(job.status, "failed");
    assert.equal(job.error, "duplicate of activity 123");
});

test("an expired Strava token is refreshed and the new pair stored", async () => {
    await connectStrava("user-a");
    await User.updateOne({ authgearId: "user-a" }, { $set: { "strava.expiresAt": 1 } });
    await request(app).post("/api/workouts").set(as("user-a")).send(payload()).expect(201);

    await createWorker(deps).tick();
    assert.deepEqual(deps.strava.calls.find(([name]) => name === "refresh"), ["refresh", "refresh-1"]);
    assert.equal(deps.strava.calls.find(([name]) => name === "upload")[1], "access-2");
    const stored = await User.findOne({ authgearId: "user-a" });
    assert.equal(deps.sealer.open(stored.strava.refreshToken), "refresh-2");
});

test("the webhook verifies its subscription and honours deauthorization", async () => {
    const ok = await request(app).get("/api/strava/webhook").query({ "hub.mode": "subscribe", "hub.verify_token": "verify-me", "hub.challenge": "abc" }).expect(200);
    assert.deepEqual(ok.body, { "hub.challenge": "abc" });
    await request(app).get("/api/strava/webhook").query({ "hub.mode": "subscribe", "hub.verify_token": "wrong" }).expect(403);

    await connectStrava("user-a");
    deps.strava.athleteError = new StravaError(401, { message: "Authorization Error" });
    await request(app).post("/api/strava/webhook").send({ object_type: "athlete", aspect_type: "update", owner_id: 42, object_id: 42, updates: { authorized: "false" } }).expect(200);
    const { body } = await request(app).get("/api/me").set(as("user-a")).expect(200);
    assert.equal(body.user.strava.connected, false);
});

test("a forged deauthorization doesn't disconnect anyone while Strava still accepts their token", async () => {
    await connectStrava("user-a");
    const deauth = { object_type: "athlete", aspect_type: "update", owner_id: 42, object_id: 42, updates: { authorized: "false" } };

    await request(app).post("/api/strava/webhook").send(deauth).expect(200);
    assert.ok(deps.strava.calls.some(([name]) => name === "getAthlete"), "asked Strava");
    let me = await request(app).get("/api/me").set(as("user-a")).expect(200);
    assert.equal(me.body.user.strava.connected, true, "token still works: forged");

    // Strava unreachable or rate limited: keep the connection rather than guess.
    deps.strava.athleteError = new StravaError(429, { message: "Rate Limit Exceeded" });
    await request(app).post("/api/strava/webhook").send(deauth).expect(200);
    me = await request(app).get("/api/me").set(as("user-a")).expect(200);
    assert.equal(me.body.user.strava.connected, true);
});

test("an activity deletion only touches the owner's workouts", async () => {
    await connectStrava("user-a");
    await request(app).post("/api/workouts").set(as("user-a")).send(payload()).expect(201);
    // Another account's workout that happens to carry the same activity id.
    const other = (await WorkoutJob.findOne()).toObject();
    delete other._id;
    await WorkoutJob.create({ ...other, userId: (await User.create({ authgearId: "user-b" }))._id, workoutId: crypto.randomUUID() });
    await WorkoutJob.updateMany({}, { $set: { stravaActivityId: 7777 } });

    // Athlete 99 isn't connected: nothing changes.
    await request(app).post("/api/strava/webhook").send({ object_type: "activity", aspect_type: "delete", owner_id: 99, object_id: 7777 }).expect(200);
    assert.equal(await WorkoutJob.countDocuments({ stravaActivityId: 7777 }), 2);

    await request(app).post("/api/strava/webhook").send({ object_type: "activity", aspect_type: "delete", owner_id: 42, object_id: 7777 }).expect(200);
    const userA = await User.findOne({ authgearId: "user-a" });
    assert.equal(await WorkoutJob.countDocuments({ userId: userA._id, stravaActivityId: 7777 }), 0);
    assert.equal(await WorkoutJob.countDocuments({ stravaActivityId: 7777 }), 1, "user-b's workout keeps its link");
});

test("when Strava access ends, the workouts keep nothing from Strava", async () => {
    // §6.3: revoked on strava.com, or disconnected in TrainPane.
    for (const end of [
        () => request(app).post("/api/strava/webhook").send({ object_type: "athlete", aspect_type: "update", owner_id: 42, object_id: 42, updates: { authorized: "false" } }).expect(200),
        () => request(app).delete("/api/strava").set(as("user-a")).expect(204),
    ]) {
        deps.strava.athleteError = new StravaError(401, { message: "Authorization Error" });
        await connectStrava("user-a");
        await request(app).post("/api/workouts").set(as("user-a")).send(payload({ workout_id: crypto.randomUUID() })).expect(201);
        await WorkoutJob.updateMany({}, { $set: { stravaActivityId: 7777, stravaUploadId: 900 } });
        await end();
        const jobs = await WorkoutJob.find();
        assert.ok(jobs.length > 0, "the workouts themselves stay");
        assert.ok(jobs.every((job) => job.stravaActivityId == null && job.stravaUploadId == null));
    }
});

test("deleting the account revokes Strava and removes every workout", async () => {
    await connectStrava("user-a");
    await request(app).post("/api/workouts").set(as("user-a")).send(payload()).expect(201);
    await request(app).delete("/api/me").set(as("user-a")).expect(204);
    assert.deepEqual(deps.strava.calls.find(([name]) => name === "deauthorize"), ["deauthorize", "access-1"]);
    assert.equal(await User.countDocuments(), 0);
    assert.equal(await WorkoutJob.countDocuments(), 0);
});

test("the beta signup stores one entry per email and tells no one who is already on it", async () => {
    const signup = { email: " Ada@Example.com ", name: "Ada", platform: "macos", equipment: "KICKR RUN, Polar H10" };
    await request(app).post("/api/beta-signups").send(signup).expect(201);
    await request(app).post("/api/beta-signups").send({ ...signup, email: "ada@example.com", platform: "windows" }).expect(201);
    const stored = await BetaSignup.find();
    assert.equal(stored.length, 1);
    assert.deepEqual([stored[0].email, stored[0].platform, stored[0].equipment], ["ada@example.com", "windows", "KICKR RUN, Polar H10"]);

    const bad = await request(app).post("/api/beta-signups").send({ email: "not-an-email", platform: "macos" }).expect(400);
    assert.match(bad.body.message, /email/);
    await request(app).post("/api/beta-signups").send({ email: "b@example.com", platform: "linux" }).expect(400);

    await request(app).post("/api/beta-signups").send({ email: "bot@example.com", platform: "macos", website: "http://spam" }).expect(201);
    assert.equal(await BetaSignup.countDocuments(), 1, "the hidden field drops bots");
});

test("the beta signup answers the landing page's origin only", async () => {
    const allowed = await request(app).options("/api/beta-signups").set("Origin", "https://trainpane.com").expect(204);
    assert.equal(allowed.headers["access-control-allow-origin"], "https://trainpane.com");
    const other = await request(app).options("/api/beta-signups").set("Origin", "https://evil.example").expect(204);
    assert.equal(other.headers["access-control-allow-origin"], undefined);
});

test("the admin secret lists beta signups and clears them", async () => {
    await request(app).post("/api/beta-signups").send({ email: "ada@example.com", platform: "macos", equipment: "KICKR RUN" }).expect(201);
    clock += 1000;
    await request(app).post("/api/beta-signups").send({ email: "bo@example.com", name: "Bo", platform: "windows" }).expect(201);
    const admin = { Authorization: "Bearer admin-secret" };

    await request(app).get("/api/admin/beta-signups").expect(401);
    await request(app).get("/api/admin/beta-signups").set({ Authorization: "Bearer wrong" }).expect(401);
    // An account's token is not the secret.
    await request(app).get("/api/admin/beta-signups").set(as("user-a")).expect(401);

    const { body } = await request(app).get("/api/admin/beta-signups").set(admin).expect(200);
    assert.deepEqual(body.signups.map((s) => s.email).sort(), ["ada@example.com", "bo@example.com"]);
    const ada = body.signups.find((s) => s.email === "ada@example.com");
    assert.deepEqual([ada.platform, ada.equipment, ada.invitedAt], ["macos", "KICKR RUN", null]);

    await request(app).delete(`/api/admin/beta-signups/${ada.id}`).expect(401);
    await request(app).delete(`/api/admin/beta-signups/${ada.id}`).set(admin).expect(204);
    await request(app).delete(`/api/admin/beta-signups/${ada.id}`).set(admin).expect(404);
    await request(app).delete("/api/admin/beta-signups/not-an-id").set(admin).expect(404);
    const after = await request(app).get("/api/admin/beta-signups").set(admin).expect(200);
    assert.deepEqual(after.body.signups.map((s) => s.email), ["bo@example.com"]);
});

test("the admin secret marks a signup invited and back", async () => {
    await request(app).post("/api/beta-signups").send({ email: "ada@example.com", platform: "macos" }).expect(201);
    const admin = { Authorization: "Bearer admin-secret" };
    const { body: { signups: [ada] } } = await request(app).get("/api/admin/beta-signups").set(admin).expect(200);

    await request(app).patch(`/api/admin/beta-signups/${ada.id}`).send({ invited: true }).expect(401);
    await request(app).patch(`/api/admin/beta-signups/${ada.id}`).set(admin).send({ invited: "yes" }).expect(400);
    await request(app).patch(`/api/admin/beta-signups/${ada.id}`).set(admin).send({}).expect(400);
    await request(app).patch("/api/admin/beta-signups/not-an-id").set(admin).send({ invited: true }).expect(404);
    await request(app).patch("/api/admin/beta-signups/0123456789abcdef01234567").set(admin).send({ invited: true }).expect(404);

    const invited = await request(app).patch(`/api/admin/beta-signups/${ada.id}`).set(admin).send({ invited: true }).expect(200);
    assert.equal(invited.body.signup.email, "ada@example.com");
    assert.equal(invited.body.signup.invitedAt, new Date(clock).toISOString());
    const listed = await request(app).get("/api/admin/beta-signups").set(admin).expect(200);
    assert.equal(listed.body.signups[0].invitedAt, new Date(clock).toISOString(), "still on the list");

    const undone = await request(app).patch(`/api/admin/beta-signups/${ada.id}`).set(admin).send({ invited: false }).expect(200);
    assert.equal(undone.body.signup.invitedAt, null);
});

test("the admin secret reads metrics totals, with nothing that names an athlete", async () => {
    // Usage and crash reports are stamped with the real time, so the range follows it.
    clock = Date.now();
    const admin = { Authorization: "Bearer admin-secret" };
    await request(app).get("/api/admin/metrics").expect(401);
    await request(app).get("/api/admin/metrics").set(as("user-a")).expect(401);

    await request(app).post("/api/beta-signups").send({ email: "ada@example.com", platform: "macos" }).expect(201);
    const batch = (installId, appVersion) => ({
        installId, appVersion, os: "macOS 15.3", cpu: "arm64", launches: 2,
        panels: { landscape: 120 },
        workouts: [{ kind: "ride", plan: true, erg: true, minutes: 30, outcome: "pushed" }],
        pushes: [{ ok: true, code: "complete", seconds: 12 }],
        problems: { "ble.warn": 2 },
        landscape: { frames: 1000, framesOver20ms: 10 },
    });
    await request(app).post("/api/usage").send(batch("install-aaaa-1111", "0.4.0")).expect(204);
    await request(app).post("/api/usage").send(batch("install-aaaa-1111", "0.4.0")).expect(204);
    await request(app).post("/api/usage").send(batch("install-bbbb-2222", "0.5.0")).expect(204);
    await CrashReport.create({ appVersion: "0.4.0", report: "secret-report", log: "secret-log", note: "Ending a ride" });
    await UsageBatch.create({ ...batch("install-old-0000", "0.3.0"), createdAt: new Date(clock - 40 * 86_400_000) });

    const { body } = await request(app).get("/api/admin/metrics").query({ days: 7 }).set(admin).expect(200);
    assert.equal(body.range.days, 7);
    assert.equal(body.betaSignups.total, 1);
    assert.equal(body.usage.installs, 2, "the 40-day-old batch is out of range");
    assert.equal(body.usage.launches, 6);
    assert.equal(body.usage.workouts, 3);
    assert.deepEqual(body.usage.installsByVersion, [{ key: "0.4.0", value: 1 }, { key: "0.5.0", value: 1 }]);
    assert.deepEqual(body.usage.panelMinutes, [{ key: "landscape", value: 6 }]);
    assert.equal(body.usage.landscape.percentOver20ms, 1);
    assert.equal(body.usage.daily.length, 8, "one row per day, today included");
    assert.equal(body.crashes.total, 1);
    assert.equal(body.crashes.latest[0].note, "Ending a ride");

    const text = JSON.stringify(body);
    for (const secret of ["ada@example.com", "install-aaaa-1111", "secret-report", "secret-log"]) {
        assert.ok(!text.includes(secret), `${secret} stays out of the metrics`);
    }

    const wide = await request(app).get("/api/admin/metrics").query({ days: 500 }).set(admin).expect(200);
    assert.equal(wide.body.range.days, 90);
    assert.equal(wide.body.usage.installs, 3);
});

test("the admin routes don't exist without a secret", async () => {
    const open = createApp(makeDeps({ config: { ...deps.config, adminToken: null } }));
    await request(open).get("/api/admin/beta-signups").expect(404);
    await request(open).get("/api/admin/beta-signups").set({ Authorization: "Bearer " }).expect(404);
});

test("crash reports are taken signed in or not, and deleted with the account", async () => {
    const report = { app_version: "0.1.0", build: "1", macos: "Version 15.1", report_name: "TrainPane-2026-10-12.ips", report: "{\"app_name\":\"TrainPane\"}", log: "x".repeat(1_200_000), note: "Ending a ride" };
    await request(app).post("/api/crash-reports").send(report).expect(201);
    await request(app).get("/api/me").set(as("user-a")).expect(200);
    await request(app).post("/api/crash-reports").set(as("user-a")).send(report).expect(201);
    await request(app).post("/api/crash-reports").set(as("not-a-user-token")).send(report).expect(401);
    await request(app).post("/api/crash-reports").send({ ...report, report: "" }).expect(400);
    await request(app).post("/api/crash-reports").set(as("user-new")).send(report).expect(201);
    assert.equal(await User.countDocuments({ authgearId: "user-new" }), 0, "a crash report never creates an account");

    const stored = await CrashReport.find().sort({ createdAt: 1 });
    assert.equal(stored.length, 3);
    assert.equal(stored[0].userId, undefined);
    assert.ok(stored[1].userId);
    assert.equal(stored[0].log.length, 700_000, "the log is capped");

    await request(app).delete("/api/me").set(as("user-a")).expect(204);
    assert.equal(await CrashReport.countDocuments(), 2);
});

test("keeps each account's Territory board, and deletes it with the account", async () => {
    const empty = await request(app).get("/api/territory").set(as("user-a")).expect(200);
    assert.equal(empty.body.board, null, "nothing saved yet: the app starts a fresh board");

    const board = Buffer.concat([Buffer.from("TPT1"), Buffer.alloc(2_000_000, 7)]).toString("base64");
    await request(app).put("/api/territory").set(as("user-a")).send({ board }).expect(200);
    const saved = await request(app).get("/api/territory").set(as("user-a")).expect(200);
    assert.equal(saved.body.board, board, "boards over the usual 1 MB body limit fit");
    assert.ok(saved.body.updatedAt);
    const other = await request(app).get("/api/territory").set(as("user-b")).expect(200);
    assert.equal(other.body.board, null, "one account's board isn't another's");

    await request(app).put("/api/territory").set(as("user-a")).send({ board: Buffer.from("nope").toString("base64") }).expect(400);
    await request(app).put("/api/territory").set(as("user-a")).send({ board: "not base64!" }).expect(400);
    const replaced = Buffer.from("TPT1second").toString("base64");
    await request(app).put("/api/territory").send({ board: replaced }).expect(401);
    await request(app).put("/api/territory").set(as("user-a")).send({ board: replaced }).expect(200);
    assert.equal((await request(app).get("/api/territory").set(as("user-a"))).body.board, replaced);
    assert.equal(await TerritoryBoard.countDocuments(), 1);

    await request(app).delete("/api/me").set(as("user-a")).expect(204);
    assert.equal(await TerritoryBoard.countDocuments(), 0);
});

test("keeps equipment reports once per workout, only known fields, and deletes them with the account", async () => {
    const report = {
        workoutId: "0f8fad5b-d9cb-469f-a165-70867728950e",
        workoutKind: "ride",
        workoutSeconds: 3600,
        appVersion: "0.3.9",
        os: "macOS 15.3",
        devices: [{
            name: "KICKR CORE",
            manufacturer: "Wahoo Fitness",
            firmware: "4.2.1",
            services: ["FTMS", "Battery?"],
            roles: ["power", "erg", "telepathy"],
            secondsConnected: 3590,
            drops: 1,
            longestGapSeconds: 2.5,
            connectMs: 900,
            controls: { sent: 40, accepted: 39, refused: 1, firstResponseMs: 120 },
            worked: true,
            note: "x".repeat(500),
            serial: "SN123456",
        }],
    };
    await request(app).post("/api/device-reports").send(report).expect(401);
    const created = await request(app).post("/api/device-reports").set(as("user-a")).send(report).expect(201);
    const kept = created.body.report.devices[0];
    assert.deepEqual(kept.services, ["FTMS"]);
    assert.deepEqual(kept.roles, ["power", "erg"]);
    assert.equal(kept.note.length, 200);
    assert.equal(kept.serial, undefined, "fields outside the report format are dropped");
    assert.equal(kept.controls.firstResponseMs, 120);

    const again = await request(app).post("/api/device-reports").set(as("user-a")).send(report).expect(200);
    assert.equal(again.body.duplicate, true);
    await request(app).post("/api/device-reports").set(as("user-a")).send({ ...report, devices: [] }).expect(400);
    await request(app).post("/api/device-reports").set(as("user-a")).send({ ...report, workoutKind: "row" }).expect(400);
    await request(app).post("/api/device-reports").set(as("user-b")).send(report).expect(201);

    const mine = await request(app).get("/api/device-reports").set(as("user-a")).expect(200);
    assert.equal(mine.body.reports.length, 1);
    assert.equal(mine.body.reports[0].devices[0].name, "KICKR CORE");

    const totals = await summarizeHardware();
    assert.equal(totals.reports, 2);
    const power = totals.rows.find((r) => r.role === "power");
    assert.deepEqual(
        { manufacturer: power.manufacturer, model: power.model, firmware: power.firmware, reports: power.reports, athletes: power.athletes, worked: power.worked, failed: power.failed },
        { manufacturer: "Wahoo Fitness", model: "KICKR CORE", firmware: "4.2.1", reports: 2, athletes: 2, worked: 2, failed: 0 },
        "a device without a model is counted under its name"
    );
    assert.equal(power.dropsPerHour, 1, "2 drops over 7180 s");
    assert.ok(await saveWeeklySummary(Date.parse("2026-10-18T00:00:00Z")));
    assert.equal(await saveWeeklySummary(Date.parse("2026-10-20T00:00:00Z")), null, "one a week");
    assert.ok(await saveWeeklySummary(Date.parse("2026-10-25T00:00:00Z")));

    await request(app).delete("/api/me").set(as("user-a")).expect(204);
    assert.equal(await DeviceReport.countDocuments(), 1, "only the other account's report is left");
});

test("keeps usage batches without an account, only in the shape the core sends", async () => {
    const body = {
        installId: "6f1c2a9e-0b7d-4d1e-9a51-3c2b8e7f6d40",
        appVersion: "0.4.0",
        os: "macOS 15.3",
        cpu: "arm64",
        launches: 2,
        panels: { landscape: 90, inbox: 5 },
        workouts: [{ kind: "ride", plan: true, erg: true, minutes: 30, outcome: "pushed" }, { kind: "row", outcome: "pushed" }],
        pushes: [{ ok: true, code: "complete", seconds: 12 }, { ok: false, code: "<b>" }],
        problems: { "ble.warn": 2, "anything else": 9 },
        landscape: { minutes: 1, frames: 3600, framesOver20ms: 2 },
        onboarding: { furthest: { account: 1 }, finished: 0 },
        email: "someone@example.com",
    };
    await request(app).post("/api/usage").send(body).expect(204);
    await request(app).post("/api/usage").send({ ...body, installId: "x" }).expect(400);
    const [kept] = await UsageBatch.find().lean();
    assert.equal(kept.email, undefined);
    assert.deepEqual(kept.panels, { landscape: 90 });
    assert.equal(kept.workouts.length, 1);
    assert.equal(kept.pushes.length, 1);
    assert.deepEqual(kept.problems, { "ble.warn": 2 });
    assert.equal(kept.landscape.framesOver20ms, 2);
    assert.equal(kept.userId, undefined, "never tied to an account");
});

test("the rate budget pauses short of Strava's limits until the window resets", () => {
    let t = Date.parse("2026-10-12T18:05:00Z");
    const budget = createRateBudget({ now: () => t });
    assert.equal(budget.waitMs(), 0, "nothing seen yet");

    budget.record({ "x-ratelimit-limit": "400,4000", "x-ratelimit-usage": "100,1000" });
    assert.equal(budget.waitMs(), 0);

    budget.record({ "x-ratelimit-limit": "400,4000", "x-ratelimit-usage": "365,1000" });
    assert.equal(budget.waitMs(), 10 * 60 * 1000, "until 18:15, when the 15-minute window resets");
    t = Date.parse("2026-10-12T18:15:00Z");
    assert.equal(budget.waitMs(), 0, "a count from a past window no longer applies");

    budget.record({ "x-ratelimit-limit": "400,4000", "x-ratelimit-usage": "10,3900" });
    assert.equal(budget.waitMs(), Date.parse("2026-10-13T00:00:00Z") - t, "the daily limit waits for midnight UTC");
});

test("the Strava client reads the limit headers and the worker waits", async () => {
    const budget = createRateBudget({ now: () => clock });
    const fetchImpl = async () => new Response(JSON.stringify({ id: 1 }), {
        status: 201,
        headers: { "X-RateLimit-Limit": "400,4000", "X-RateLimit-Usage": "399,1000" },
    });
    const client = createStravaClient({ clientId: "1", clientSecret: "s", fetchImpl, budget });
    await client.getUpload("token", 1);
    assert.ok(client.rateLimitWaitMs() > 0);

    await connectStrava("user-a");
    await request(app).post("/api/workouts").set(as("user-a")).send(payload()).expect(201);
    deps.strava.rateLimitWaitMs = () => 60_000;
    const worker = createWorker(deps);
    assert.equal(await worker.tick(), false, "paused: the job waits");
    assert.equal(deps.strava.calls.some(([name]) => name === "upload"), false);
    deps.strava.rateLimitWaitMs = () => 0;
    assert.equal(await worker.tick(), true);
    assert.ok(deps.strava.calls.some(([name]) => name === "upload"));
});

test("the account page can call the API and connect Strava back to itself", async () => {
    const preflight = await request(app).options("/api/me").set("Origin", "https://trainpane.com").expect(204);
    assert.equal(preflight.headers["access-control-allow-origin"], "https://trainpane.com");
    assert.match(preflight.headers["access-control-allow-headers"], /Authorization/);
    const me = await request(app).get("/api/me").set("Origin", "https://trainpane.com").set(as("user-a")).expect(200);
    assert.equal(me.headers["access-control-allow-origin"], "https://trainpane.com");

    const { body } = await request(app).post("/api/strava/connect").set(as("user-a")).send({ returnTo: "web" }).expect(200);
    const state = new URL(body.url).searchParams.get("state");
    const res = await request(app).get("/api/strava/callback").query({ state, code: "c", scope: "read,activity:write" });
    assert.equal(res.headers.location, "https://trainpane.com/account/?status=connected");
});

test("the webhook refuses private, plain-http and credential-in-URL addresses", async () => {
    await request(app).get("/api/me").set(as("user-a")).expect(200);
    for (const url of ["http://example.com/hook", "https://localhost/hook", "https://10.1.2.3/hook", "https://[::1]/hook", "https://169.254.169.254/latest", "https://user:pw@example.com/hook", "https://box.private.test/hook", "not a url"]) {
        const res = await request(app).put("/api/me/webhook").set(as("user-a")).send({ url }).expect(400);
        assert.ok(res.body.message, url);
    }
    assert.equal((await User.findOne({ authgearId: "user-a" })).webhook, null);
});

test("a webhook gets each pushed workout with Basic auth, without Strava connected", async () => {
    const saved = await request(app).put("/api/me/webhook").set(as("user-a"))
        .send({ url: "https://hooks.example.com/trainpane", username: "peter", password: "s3cret" }).expect(200);
    assert.deepEqual(saved.body.user.webhook, { configured: true, url: "https://hooks.example.com/trainpane", username: "peter", hasPassword: true });
    assert.equal(JSON.stringify(saved.body).includes("s3cret"), false, "the password never leaves the API");
    assert.notEqual((await User.findOne({ authgearId: "user-a" })).webhook.password, "s3cret", "stored sealed");

    const { body } = await request(app).post("/api/workouts").set(as("user-a")).send(payload()).expect(201);
    assert.equal(body.job.status, "skipped", "no Strava: webhook only");
    assert.equal(body.job.webhookStatus, "pending");

    const worker = createWorker(deps);
    assert.equal(await worker.tick(), true);
    const [call] = deps.webhookFetch.calls;
    assert.equal(call.url, "https://hooks.example.com/trainpane");
    assert.equal(call.headers.Authorization, `Basic ${Buffer.from("peter:s3cret").toString("base64")}`);
    assert.equal(call.redirect, "manual");
    assert.equal(call.json.event, "workout.pushed");
    assert.equal(call.json.workout.workoutId, payload().workout_id);
    assert.equal(call.json.workout.samples.length, 2);
    assert.equal(call.json.workout.startDateUtc, payload().start_date_utc);
    assert.equal(call.json.workout.trainer, true);
    assert.match(call.json.tcx, /<TrainingCenterDatabase/);
    assert.equal((await WorkoutJob.findById(body.job.id)).webhookStatus, "delivered");
    assert.equal(deps.strava.calls.some(([name]) => name === "upload"), false);

    // Resaving without a password keeps it; the test endpoint uses the saved one.
    await request(app).put("/api/me/webhook").set(as("user-a")).send({ url: "https://hooks.example.com/v2", username: "peter" }).expect(200);
    await request(app).post("/api/me/webhook/test").set(as("user-a")).expect(200);
    const test = deps.webhookFetch.calls.at(-1);
    assert.equal(test.json.event, "test");
    assert.equal(test.headers.Authorization, `Basic ${Buffer.from("peter:s3cret").toString("base64")}`);

    deps.webhookFetch.status = 401;
    const refused = await request(app).post("/api/me/webhook/test").set(as("user-a")).expect(502);
    assert.match(refused.body.message, /username or password/);
});

test("a failing webhook retries with backoff and doesn't hold up Strava", async () => {
    await connectStrava("user-a");
    await request(app).put("/api/me/webhook").set(as("user-a")).send({ url: "https://hooks.example.com/x" }).expect(200);
    const { body } = await request(app).post("/api/workouts").set(as("user-a")).send(payload()).expect(201);
    assert.equal(body.job.status, "approved", "Strava connected: uploaded as well");
    deps.webhookFetch.status = 500;
    deps.strava.rateLimitWaitMs = () => 60_000;
    const worker = createWorker(deps);

    assert.equal(await worker.tick(), true, "the webhook runs while Strava is paused");
    let job = await WorkoutJob.findById(body.job.id);
    assert.equal(job.webhookStatus, "pending");
    assert.equal(job.webhookAttempts, 1);
    assert.match(job.webhookError, /500/);
    assert.equal(await worker.tick(), false, "waits out the backoff");

    for (let attempt = 2; attempt <= 5; attempt++) {
        clock += 2 ** attempt * 30_000 + 1;
        await worker.tick();
    }
    job = await WorkoutJob.findById(body.job.id);
    assert.equal(job.webhookStatus, "failed");
    assert.equal(job.status, "approved", "the Strava upload is untouched");
});

test("at the athlete cap, Connect Strava becomes a waitlist", async () => {
    deps.config.stravaAthleteCap = 1;
    await connectStrava("user-a");
    let me = await request(app).get("/api/me").set(as("user-b")).expect(200);
    assert.deepEqual([me.body.user.strava.full, me.body.user.strava.waitlisted], [true, false]);
    const refused = await request(app).post("/api/strava/connect").set(as("user-b")).send({}).expect(409);
    assert.equal(refused.body.full, true);
    await request(app).post("/api/strava/connect").set(as("user-a")).send({}).expect(200); // a connected athlete can reconnect

    const joined = await request(app).post("/api/strava/waitlist").set(as("user-b")).send({ email: "bo@example.com" }).expect(200);
    assert.equal(joined.body.user.strava.waitlisted, true);
    const first = (await User.findOne({ authgearId: "user-b" })).stravaWaitlist.requestedAt;
    clock += 60_000;
    await request(app).post("/api/strava/waitlist").set(as("user-b")).send({}).expect(200);
    const again = await User.findOne({ authgearId: "user-b" });
    assert.equal(again.stravaWaitlist.requestedAt.getTime(), first.getTime(), "keeps their place");
    assert.equal(again.stravaWaitlist.email, "bo@example.com");
    await request(app).post("/api/strava/waitlist").set(as("user-a")).send({}).expect(409); // already connected

    // A spot opens: user-b connects and leaves the waitlist.
    deps.config.stravaAthleteCap = 2;
    deps.strava.tokenResponse = { ...deps.strava.tokenResponse, athlete: { id: 43, firstname: "Bo", lastname: "Runner" } };
    await connectStrava("user-b");
    me = await request(app).get("/api/me").set(as("user-b")).expect(200);
    assert.equal(me.body.user.strava.connected, true);
    assert.equal((await User.findOne({ authgearId: "user-b" })).stravaWaitlist ?? null, null);
});

test("sealed tokens round-trip and refuse tampering", () => {
    const sealer = createSealer(Buffer.alloc(32, 7).toString("base64"));
    const sealed = sealer.seal("secret");
    assert.equal(sealer.open(sealed), "secret");
    assert.notEqual(sealer.seal("secret"), sealed, "fresh IV each time");
    const parts = sealed.split(".");
    parts[3] = Buffer.from("other").toString("base64url");
    assert.throws(() => sealer.open(parts.join(".")));
    assert.throws(() => createSealer(Buffer.alloc(16).toString("base64")), /32 bytes/);
});
