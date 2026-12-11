// Moves approved workouts to Strava, and delivers pushed workouts to the athlete's webhook
// (src/webhook.js). Runs in the API process on a timer; each tick takes one job at a
// time, so a slow Strava or webhook never blocks requests.
//
//   approved   → build the TCX, POST /uploads, store the upload id → processing
//   processing → GET /uploads/:id until it names an activity (complete) or an error
//
// Short of Strava's shared rate limits (src/rateLimit.js) the worker pauses until the
// window resets. A 429 anyway puts the job back until that window resets. Other
// failures retry with backoff, then mark the job failed with Strava's message.

const User = require("./models/User");
const WorkoutJob = require("./models/WorkoutJob");
const { buildTcx } = require("./tcx");
const { validAccessToken } = require("./stravaTokens");
const { deliver, payloadFor } = require("./webhook");

const MAX_ATTEMPTS = 5;
// After a 429 with no reset known from the budget.
const RATE_LIMIT_WAIT_MS = 15 * 60 * 1000;
const POLL_INTERVAL_MS = 3000;
// Strava usually processes a TCX in seconds; past this it is treated as stuck.
const PROCESSING_TIMEOUT_MS = 10 * 60 * 1000;

function createWorker(deps) {
    const now = deps.now || (() => Date.now());

    async function fail(job, message) {
        await WorkoutJob.updateOne({ _id: job._id }, { $set: { status: "failed", error: message } });
    }

    async function retryLater(job, error, status) {
        const update = { status, error: error.message };
        if (error.rateLimited) {
            const wait = deps.strava.rateLimitWaitMs?.() || RATE_LIMIT_WAIT_MS;
            update.nextAttemptAt = new Date(now() + wait);
        } else {
            const attempts = job.attempts + 1;
            if (attempts >= MAX_ATTEMPTS || error.notConnected) return fail(job, error.message);
            update.attempts = attempts;
            update.nextAttemptAt = new Date(now() + 2 ** attempts * 30_000);
        }
        await WorkoutJob.updateOne({ _id: job._id }, { $set: update });
    }

    async function startUpload(job) {
        const user = await User.findById(job.userId);
        if (!user) return fail(job, "Account no longer exists");
        let accessToken;
        try {
            accessToken = await validAccessToken(user, deps);
        } catch (error) {
            return retryLater(job, error, "approved");
        }

        let tcx;
        try {
            tcx = buildTcx(job);
        } catch (error) {
            return fail(job, error.message);
        }

        try {
            const upload = await deps.strava.upload(accessToken, {
                tcx,
                filename: `${job.workoutId}.tcx`,
                name: job.name,
                description: job.description,
                trainer: job.trainer,
                sportType: job.sport_type,
                externalId: `trainpane-${job.workoutId}`,
            });
            if (upload.error) return fail(job, upload.error);
            await WorkoutJob.updateOne(
                { _id: job._id },
                { $set: { status: "processing", stravaUploadId: upload.id, processingSince: new Date(now()), attempts: 0, error: "", nextAttemptAt: new Date(now() + POLL_INTERVAL_MS) } }
            );
        } catch (error) {
            await retryLater(job, error, "approved");
        }
    }

    async function checkUpload(job) {
        const user = await User.findById(job.userId);
        if (!user) return fail(job, "Account no longer exists");
        try {
            const accessToken = await validAccessToken(user, deps);
            const upload = await deps.strava.getUpload(accessToken, job.stravaUploadId);
            if (upload.error) return fail(job, upload.error);
            if (upload.activity_id) {
                await WorkoutJob.updateOne(
                    { _id: job._id },
                    { $set: { status: "complete", stravaActivityId: upload.activity_id, uploadedAt: new Date(now()), error: "" } }
                );
                return;
            }
            if (now() - job.processingSince.getTime() > PROCESSING_TIMEOUT_MS) {
                return fail(job, `Strava is still processing upload ${job.stravaUploadId}; check it on strava.com`);
            }
            await WorkoutJob.updateOne({ _id: job._id }, { $set: { nextAttemptAt: new Date(now() + POLL_INTERVAL_MS) } });
        } catch (error) {
            await retryLater(job, error, "processing");
        }
    }

    /// Sends a pushed workout to the athlete's webhook, retrying with backoff.
    async function deliverWebhook(job) {
        const user = await User.findById(job.userId);
        if (!user?.webhook) {
            await WorkoutJob.updateOne({ _id: job._id }, { $set: { webhookStatus: "failed", webhookError: "The webhook was removed" } });
            return;
        }
        try {
            await deliver(user.webhook, payloadFor(job), deps);
            await WorkoutJob.updateOne({ _id: job._id }, { $set: { webhookStatus: "delivered", webhookError: "", webhookDeliveredAt: new Date(now()) } });
        } catch (error) {
            const attempts = (job.webhookAttempts || 0) + 1;
            const update = attempts >= MAX_ATTEMPTS
                ? { webhookStatus: "failed", webhookError: error.message, webhookAttempts: attempts }
                : { webhookError: error.message, webhookAttempts: attempts, webhookNextAt: new Date(now() + 2 ** attempts * 30_000) };
            await WorkoutJob.updateOne({ _id: job._id }, { $set: update });
        }
    }

    let pausedUntil = 0;

    /// Handles at most one due job. Returns true when it did something.
    async function tick() {
        // Webhooks first: they don't count against Strava's limits, so a Strava pause
        // doesn't hold them up.
        const toDeliver = await WorkoutJob.findOneAndUpdate(
            { webhookStatus: "pending", webhookNextAt: { $lte: new Date(now()) } },
            { $set: { webhookNextAt: new Date(now() + 60_000) } },
            { sort: { webhookNextAt: 1 } }
        );
        if (toDeliver) {
            await deliverWebhook(toDeliver);
            return true;
        }
        // Jobs stay where they are while paused; nothing is lost, only delayed.
        const wait = deps.strava.rateLimitWaitMs?.() ?? 0;
        if (wait > 0) {
            if (now() + wait > pausedUntil) {
                pausedUntil = now() + wait;
                console.warn(`Upload worker: near Strava's rate limit, pausing ${Math.ceil(wait / 1000)} s`);
            }
            return false;
        }
        const due = { nextAttemptAt: { $lte: new Date(now()) } };
        // Claiming by pushing nextAttemptAt forward keeps a second worker (or an
        // overlapping tick) off the same job.
        const claim = { $set: { nextAttemptAt: new Date(now() + 60_000) } };
        const toUpload = await WorkoutJob.findOneAndUpdate({ status: "approved", ...due }, claim, { sort: { nextAttemptAt: 1 } });
        if (toUpload) {
            await startUpload(toUpload);
            return true;
        }
        const toCheck = await WorkoutJob.findOneAndUpdate({ status: "processing", ...due }, claim, { sort: { nextAttemptAt: 1 } });
        if (toCheck) {
            await checkUpload(toCheck);
            return true;
        }
        return false;
    }

    let timer = null;
    let running = false;
    return {
        tick,
        start(intervalMs = 2000) {
            timer = setInterval(async () => {
                if (running) return;
                running = true;
                try {
                    while (await tick()) { /* drain what is due */ }
                } catch (error) {
                    console.error(`Upload worker: ${error.message}`);
                } finally {
                    running = false;
                }
            }, intervalMs);
        },
        stop() {
            clearInterval(timer);
        },
    };
}

module.exports = { createWorker };
