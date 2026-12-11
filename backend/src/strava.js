// Strava's OAuth and upload endpoints. Everything that talks to strava.com is here, so the
// routes and the worker take this as a dependency and tests swap in a fake.

const API = "https://www.strava.com/api/v3";
const OAUTH = "https://www.strava.com/oauth";

/// A non-2xx answer from Strava. `rateLimited` marks a 429, which the worker retries
/// once the rate-limit window resets rather than failing the job.
class StravaError extends Error {
    constructor(status, body) {
        const message = body?.message || body?.error || `Strava answered ${status}`;
        const detail = Array.isArray(body?.errors) && body.errors.length
            ? `: ${body.errors.map((e) => [e.resource, e.field, e.code].filter(Boolean).join(" ")).join("; ")}`
            : "";
        super(`${message}${detail}`);
        this.status = status;
        this.rateLimited = status === 429;
        this.unauthorized = status === 401;
    }
}

async function parse(response, budget) {
    budget?.record(response.headers, response.status);
    const text = await response.text();
    let body = null;
    try { body = text ? JSON.parse(text) : null; } catch { body = { message: text }; }
    if (!response.ok) throw new StravaError(response.status, body);
    return body;
}

/// `budget` (src/rateLimit.js) is fed every response's rate-limit headers.
function createStravaClient({ clientId, clientSecret, fetchImpl = fetch, budget }) {
    const read = (response) => parse(response, budget);
    const postForm = (url, fields, headers = {}) => fetchImpl(url, {
        method: "POST",
        headers: { "Content-Type": "application/x-www-form-urlencoded", ...headers },
        body: new URLSearchParams(fields).toString(),
    }).then(read);

    return {
        /// How long the worker should hold off to stay inside Strava's limits (ms).
        rateLimitWaitMs() {
            return budget ? budget.waitMs() : 0;
        },

        authorizeUrl({ redirectUri, state }) {
            const params = new URLSearchParams({
                client_id: clientId,
                redirect_uri: redirectUri,
                response_type: "code",
                approval_prompt: "auto",
                scope: "read,activity:write",
                state,
            });
            return `${OAUTH}/authorize?${params}`;
        },

        /// Returns { access_token, refresh_token, expires_at, athlete }.
        exchangeCode(code) {
            return postForm(`${OAUTH}/token`, {
                client_id: clientId, client_secret: clientSecret, code, grant_type: "authorization_code",
            });
        },

        /// Returns { access_token, refresh_token, expires_at }. Strava may rotate the
        /// refresh token, so the caller always stores the one returned.
        refresh(refreshToken) {
            return postForm(`${OAUTH}/token`, {
                client_id: clientId, client_secret: clientSecret, refresh_token: refreshToken, grant_type: "refresh_token",
            });
        },

        /// GET /athlete: the cheapest call that proves a token still works. Answers 401
        /// once the athlete has revoked TrainPane.
        getAthlete(accessToken) {
            return fetchImpl(`${API}/athlete`, {
                headers: { Authorization: `Bearer ${accessToken}` },
            }).then(read);
        },

        deauthorize(accessToken) {
            return postForm(`${OAUTH}/deauthorize`, { access_token: accessToken });
        },

        /// POST /uploads — the only Strava endpoint that takes streams (HR, power,
        /// cadence). Returns the upload status: `id`, plus `activity_id` once processed
        /// or `error` when rejected.
        upload(accessToken, { tcx, filename, name, description, trainer, sportType, externalId }) {
            const form = new FormData();
            form.append("file", new Blob([tcx], { type: "application/xml" }), filename);
            form.append("data_type", "tcx");
            if (name) form.append("name", name);
            if (description) form.append("description", description);
            form.append("trainer", trainer ? "1" : "0");
            if (sportType) form.append("sport_type", sportType);
            if (externalId) form.append("external_id", externalId);
            return fetchImpl(`${API}/uploads`, {
                method: "POST",
                headers: { Authorization: `Bearer ${accessToken}` },
                body: form,
            }).then(read);
        },

        getUpload(accessToken, uploadId) {
            return fetchImpl(`${API}/uploads/${uploadId}`, {
                headers: { Authorization: `Bearer ${accessToken}` },
            }).then(read);
        },
    };
}

module.exports = { createStravaClient, StravaError };
