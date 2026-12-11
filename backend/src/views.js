// What the API returns for its records: never tokens, never the full sample series.

/// `stravaFull`: every athlete spot is taken (only GET /api/me works it out).
/// `billing`: the account's trial or subscription (src/billing.js), on GET /api/me only.
function userView(user, { stravaFull = false, billing } = {}) {
    return {
        id: String(user._id),
        strava: user.strava
            ? {
                connected: true,
                athleteId: user.strava.athleteId,
                athleteName: user.strava.athleteName,
                scope: user.strava.scope,
                connectedAt: user.strava.connectedAt,
            }
            : { connected: false, full: stravaFull, waitlisted: Boolean(user.stravaWaitlist) },
        // Never the password: only whether one is set.
        webhook: user.webhook
            ? { configured: true, url: user.webhook.url, username: user.webhook.username, hasPassword: Boolean(user.webhook.password) }
            : { configured: false },
        ftp: user.ftp ? { watts: user.ftp.watts, test: user.ftp.test, measuredAt: user.ftp.measuredAt } : null,
        ...(billing ? { billing } : {}),
        createdAt: user.createdAt,
    };
}

function jobView(job) {
    return {
        id: String(job._id),
        workoutId: job.workoutId,
        name: job.name,
        sportType: job.sport_type,
        startDateLocal: job.start_date_local,
        elapsedTime: job.elapsed_time,
        movingTime: job.moving_time,
        distance: job.distance,
        summary: job.summary,
        sampleCount: Array.isArray(job.samples) ? job.samples.length : job.sampleCount,
        status: job.status,
        error: job.error || "",
        stravaActivityId: job.stravaActivityId ?? null,
        stravaActivityUrl: job.stravaActivityId ? `https://www.strava.com/activities/${job.stravaActivityId}` : null,
        uploadedAt: job.uploadedAt ?? null,
        webhookStatus: job.webhookStatus ?? null,
        webhookError: job.webhookError || "",
        createdAt: job.createdAt,
        updatedAt: job.updatedAt,
    };
}

module.exports = { userView, jobView };
