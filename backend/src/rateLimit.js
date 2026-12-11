// Strava's rate limits are shared by every TrainPane user: one app, one budget. Every
// response carries the app's usage, e.g.
//
//   X-RateLimit-Limit: 400,4000     (per 15 minutes, per day)
//   X-RateLimit-Usage: 12,345
//
// The 15-minute window resets on the quarter hour (:00, :15, :30, :45) and the daily one
// at midnight UTC. The worker asks `waitMs()` before each job and pauses short of either
// limit, so a busy evening slows uploads down instead of earning 429s. A 429 anyway (a
// burst from sign-ins, or a limit the headers don't show, like Strava's separate read
// limit) holds everything off until the window it hit resets.

const QUARTER_HOUR_MS = 15 * 60 * 1000;
const DAY_MS = 24 * 60 * 60 * 1000;
// Pause at this share of a limit, leaving room for sign-ins, connects and polls.
const SHORT_MARGIN = 0.9;
const DAILY_MARGIN = 0.95;

function pair(value) {
    const parts = String(value || "").split(",").map((part) => Number(part.trim()));
    return parts.length >= 2 && parts.every(Number.isFinite) ? parts : null;
}

function createRateBudget({ now = () => Date.now() } = {}) {
    let seen = null; // { at, limit: [short, daily], usage: [short, daily] }
    let blockedUntil = 0; // set by a 429

    return {
        /// Reads the limit headers from a Strava response (a fetch Headers, or a plain
        /// object) and its status.
        record(headers, status) {
            const get = (name) => (typeof headers?.get === "function" ? headers.get(name) : headers?.[name.toLowerCase()]);
            const limit = pair(get("X-RateLimit-Limit"));
            const usage = pair(get("X-RateLimit-Usage"));
            const t = now();
            if (limit && usage) seen = { at: t, limit, usage };
            if (status === 429) {
                // The daily limit if the headers say it is spent, else the 15-minute one.
                const dailySpent = limit && usage && usage[1] >= limit[1];
                const reset = dailySpent
                    ? Math.floor(t / DAY_MS) * DAY_MS + DAY_MS
                    : Math.floor(t / QUARTER_HOUR_MS) * QUARTER_HOUR_MS + QUARTER_HOUR_MS;
                blockedUntil = Math.max(blockedUntil, reset);
            }
        },

        /// How long to hold off before the next Strava call, or 0 to go ahead.
        waitMs() {
            const t = now();
            if (t < blockedUntil) return blockedUntil - t;
            if (!seen) return 0;
            const nextQuarter = Math.floor(seen.at / QUARTER_HOUR_MS) * QUARTER_HOUR_MS + QUARTER_HOUR_MS;
            const nextMidnight = Math.floor(seen.at / DAY_MS) * DAY_MS + DAY_MS;
            const [shortLimit, dailyLimit] = seen.limit;
            const [shortUsage, dailyUsage] = seen.usage;
            // A count from a window that has since reset no longer applies.
            if (t < nextMidnight && dailyUsage >= dailyLimit * DAILY_MARGIN) return nextMidnight - t;
            if (t < nextQuarter && shortUsage >= shortLimit * SHORT_MARGIN) return nextQuarter - t;
            return 0;
        },

        /// The last reading, for logs.
        snapshot() {
            return seen && { limit: seen.limit, usage: seen.usage, at: new Date(seen.at).toISOString() };
        },
    };
}

module.exports = { createRateBudget };
