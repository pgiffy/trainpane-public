// Totals for the metrics dashboard on Peter's own site (GET /api/admin/metrics): accounts,
// beta signups, usage batches, uploads, equipment reports and crash reports over the last
// N days. Counts only. No emails, install IDs, account IDs, crash logs or workout data
// leave here, so the dashboard never holds anything that identifies an athlete.

const User = require("./models/User");
const BetaSignup = require("./models/BetaSignup");
const UsageBatch = require("./models/UsageBatch");
const WorkoutJob = require("./models/WorkoutJob");
const DeviceReport = require("./models/DeviceReport");
const CrashReport = require("./models/CrashReport");
const { summarizeHardware } = require("./hardware");

const DAY_MS = 86_400_000;
// Usage and crash reports are kept 90 days, so a longer range would only look flat.
const MAX_DAYS = 90;
const FEATURES = ["plan", "erg", "gearing", "overlay", "stepChime"];

const add = (into, key, value = 1) => { into[key] = (into[key] || 0) + value; };
const dayOf = (date) => new Date(date).toISOString().slice(0, 10);
const rounded = (value, places = 2) => Math.round(value * 10 ** places) / 10 ** places;

/// [{ key, value }] from an object of counts, largest first, at most `limit` rows.
function rows(object, limit = 50) {
    return Object.entries(object)
        .map(([key, value]) => ({ key, value }))
        .sort((a, b) => b.value - a.value || a.key.localeCompare(b.key))
        .slice(0, limit);
}

/// One entry per UTC day from `from` to `to`, oldest first, so a chart has no gaps.
function emptyDays(from, to, make) {
    const days = {};
    for (let t = Date.parse(dayOf(from)); t <= to.getTime(); t += DAY_MS) days[dayOf(t)] = make();
    return days;
}

function clampDays(value) {
    const days = Math.floor(Number(value));
    if (!Number.isFinite(days) || days < 1) return 30;
    return Math.min(days, MAX_DAYS);
}

async function accountMetrics(from) {
    const [total, created, strava, waitlist, ftp, subscriptions] = await Promise.all([
        User.countDocuments(),
        User.countDocuments({ createdAt: { $gte: from } }),
        User.countDocuments({ strava: { $ne: null } }),
        User.countDocuments({ stravaWaitlist: { $ne: null } }),
        User.countDocuments({ ftp: { $ne: null } }),
        User.aggregate([{ $match: { subscription: { $ne: null } } }, { $group: { _id: "$subscription.status", count: { $sum: 1 } } }]),
    ]);
    const byStatus = Object.fromEntries(subscriptions.map((s) => [s._id, s.count]));
    return { total, created, stravaConnected: strava, stravaWaitlist: waitlist, ftpSet: ftp, subscriptions: rows(byStatus) };
}

async function signupMetrics(from) {
    const [total, invited, created, platforms] = await Promise.all([
        BetaSignup.countDocuments(),
        BetaSignup.countDocuments({ invitedAt: { $ne: null } }),
        BetaSignup.countDocuments({ createdAt: { $gte: from } }),
        BetaSignup.aggregate([{ $group: { _id: { $ifNull: ["$platform", "?"] }, count: { $sum: 1 } } }]),
    ]);
    return { total, invited, waiting: total - invited, created, platforms: rows(Object.fromEntries(platforms.map((p) => [p._id || "?", p.count]))) };
}

/// The same sums as scripts/usage.js, plus a daily series. Install IDs are only counted.
async function usageMetrics(from, to) {
    const batches = await UsageBatch.find({ createdAt: { $gte: from } }).lean();
    const daily = emptyDays(from, to, () => ({ installs: new Set(), launches: 0, workouts: 0, workoutMinutes: 0 }));
    const installs = new Set();
    const installsByVersion = {};
    const versions = {}, systems = {}, panels = {}, kinds = {}, outcomes = {}, features = {}, pushes = {}, problems = {}, onboarding = {};
    const updates = { ok: 0, failed: 0 };
    let launches = 0, workouts = 0, workoutMinutes = 0, frames = 0, over20 = 0, over33 = 0, finished = 0, pushSeconds = 0, timedPushes = 0;
    for (const b of batches) {
        installs.add(b.installId);
        const day = daily[dayOf(b.createdAt)];
        day?.installs.add(b.installId);
        const version = b.appVersion || "?";
        (installsByVersion[version] ||= new Set()).add(b.installId);
        launches += b.launches || 0;
        if (day) day.launches += b.launches || 0;
        add(versions, version, b.launches || 0);
        add(systems, `${b.os} ${b.cpu}`.trim() || "?", b.launches || 0);
        for (const [panel, seconds] of Object.entries(b.panels || {})) add(panels, panel, seconds / 60);
        for (const w of b.workouts || []) {
            workouts += 1;
            workoutMinutes += w.minutes || 0;
            if (day) { day.workouts += 1; day.workoutMinutes += w.minutes || 0; }
            add(kinds, w.kind);
            add(outcomes, w.outcome);
            for (const f of FEATURES) if (w[f]) add(features, f);
        }
        for (const p of b.pushes || []) {
            add(pushes, p.code);
            if (p.seconds != null) { pushSeconds += p.seconds; timedPushes += 1; }
        }
        for (const u of b.updates || []) updates[u.ok ? "ok" : "failed"] += 1;
        for (const [key, value] of Object.entries(b.problems || {})) add(problems, key, value);
        frames += b.landscape?.frames || 0;
        over20 += b.landscape?.framesOver20ms || 0;
        over33 += b.landscape?.framesOver33ms || 0;
        for (const [step, value] of Object.entries(b.onboarding?.furthest || {})) add(onboarding, step, value);
        finished += b.onboarding?.finished || 0;
    }
    for (const key of Object.keys(panels)) panels[key] = Math.round(panels[key]);
    return {
        batches: batches.length,
        installs: installs.size,
        launches,
        workouts,
        workoutMinutes: Math.round(workoutMinutes),
        daily: Object.entries(daily).map(([date, d]) => ({ date, installs: d.installs.size, launches: d.launches, workouts: d.workouts, workoutMinutes: Math.round(d.workoutMinutes) })),
        launchesByVersion: rows(versions, 20),
        installsByVersion: rows(Object.fromEntries(Object.entries(installsByVersion).map(([v, set]) => [v, set.size])), 20),
        launchesBySystem: rows(systems, 20),
        panelMinutes: rows(panels),
        workoutsByKind: rows(kinds),
        workoutsByOutcome: rows(outcomes),
        workoutsUsing: rows(features),
        pushOutcomes: rows(pushes),
        averagePushSeconds: timedPushes ? rounded(pushSeconds / timedPushes, 1) : null,
        problems: rows(problems, 25),
        onboarding: { furthest: rows(onboarding, 20), finished },
        landscape: {
            frames,
            percentOver20ms: frames ? rounded((100 * over20) / frames) : 0,
            percentOver33ms: frames ? rounded((100 * over33) / frames) : 0,
        },
        updates,
    };
}

async function uploadMetrics(from, to) {
    const [byStatus, byWebhook, perDay, bySport] = await Promise.all([
        WorkoutJob.aggregate([{ $match: { createdAt: { $gte: from } } }, { $group: { _id: "$status", count: { $sum: 1 } } }]),
        WorkoutJob.aggregate([{ $match: { createdAt: { $gte: from }, webhookStatus: { $ne: null } } }, { $group: { _id: "$webhookStatus", count: { $sum: 1 } } }]),
        WorkoutJob.aggregate([
            { $match: { createdAt: { $gte: from } } },
            { $group: { _id: { $dateToString: { format: "%Y-%m-%d", date: "$createdAt" } }, count: { $sum: 1 } } },
        ]),
        WorkoutJob.aggregate([{ $match: { createdAt: { $gte: from } } }, { $group: { _id: "$sport_type", count: { $sum: 1 } } }]),
    ]);
    const daily = emptyDays(from, to, () => 0);
    for (const d of perDay) if (d._id in daily) daily[d._id] = d.count;
    const statuses = Object.fromEntries(byStatus.map((s) => [s._id, s.count]));
    return {
        total: byStatus.reduce((sum, s) => sum + s.count, 0),
        byStatus: rows(statuses),
        bySport: rows(Object.fromEntries(bySport.map((s) => [s._id || "?", s.count]))),
        webhooks: rows(Object.fromEntries(byWebhook.map((s) => [s._id, s.count]))),
        daily: Object.entries(daily).map(([date, count]) => ({ date, count })),
    };
}

async function hardwareMetrics(from) {
    const [summary, recent] = await Promise.all([summarizeHardware(), DeviceReport.countDocuments({ createdAt: { $gte: from } })]);
    return { reports: summary.reports, recentReports: recent, devices: summary.rows.slice(0, 50) };
}

/// Crash counts and the latest few, without the report, log or who sent it.
async function crashMetrics(from) {
    const [total, byVersion, latest] = await Promise.all([
        CrashReport.countDocuments({ createdAt: { $gte: from } }),
        CrashReport.aggregate([{ $match: { createdAt: { $gte: from } } }, { $group: { _id: "$appVersion", count: { $sum: 1 } } }]),
        CrashReport.find({ createdAt: { $gte: from } }, { report: 0, log: 0 }).sort({ createdAt: -1 }).limit(10).lean(),
    ]);
    return {
        total,
        byVersion: rows(Object.fromEntries(byVersion.map((v) => [v._id || "?", v.count]))),
        latest: latest.map((r) => ({
            id: r._id.toString(),
            createdAt: r.createdAt,
            appVersion: r.appVersion,
            build: r.build,
            macos: r.macos,
            signedIn: Boolean(r.userId),
            note: r.note,
        })),
    };
}

async function buildMetrics({ days, now = Date.now() } = {}) {
    const span = clampDays(days);
    const to = new Date(now);
    const from = new Date(now - span * DAY_MS);
    const [accounts, betaSignups, usage, uploads, hardware, crashes] = await Promise.all([
        accountMetrics(from),
        signupMetrics(from),
        usageMetrics(from, to),
        uploadMetrics(from, to),
        hardwareMetrics(from),
        crashMetrics(from),
    ]);
    return { range: { days: span, from, to }, generatedAt: to, accounts, betaSignups, usage, uploads, hardware, crashes };
}

module.exports = { buildMetrics, clampDays, MAX_DAYS };
