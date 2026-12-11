// Connecting a Strava account to a TrainPane account, disconnecting it, and Strava's
// webhook.
//
// Connect: the app POSTs /api/strava/connect (signed in) and opens the returned URL in
// ASWebAuthenticationSession. Strava redirects to /api/strava/callback here, which
// stores the tokens and redirects to `trainpane://strava?status=…`, ending that session.

const crypto = require("crypto");
const express = require("express");
const User = require("../models/User");
const OAuthState = require("../models/OAuthState");
const WorkoutJob = require("../models/WorkoutJob");
const { validAccessToken } = require("../stravaTokens");
const { userView } = require("../views");

/// Revokes TrainPane's access at Strava (best effort: the token may already be dead) and
/// forgets the connection.
async function disconnectStrava(user, deps) {
    if (!user.strava) return;
    try {
        await deps.strava.deauthorize(await validAccessToken(user, deps));
    } catch (error) {
        console.warn(`Strava deauthorize for user ${user._id} failed: ${error.message}`);
    }
    await User.updateOne({ _id: user._id }, { $set: { strava: null } });
    await forgetStravaIds(user._id);
    user.strava = null;
}

/// Strava API Agreement §6.3: once Strava access ends, nothing Strava-derived stays. The
/// workouts are TrainPane's own recordings and stay; the Strava activity and upload IDs on
/// them go, with their View on Strava links.
function forgetStravaIds(userId) {
    return WorkoutJob.updateMany({ userId }, { $unset: { stravaActivityId: 1, stravaUploadId: 1 } });
}

/// Whether Strava has really ended this user's access. Strava doesn't sign its webhook, so
/// anyone could post a deauthorization for any athlete ID; it is only acted on once Strava
/// refuses the user's tokens (401 for a revoked access token, 400 or 401 for a revoked
/// refresh token). Other failures (rate limit, outage) throw, and the connection stays:
/// a real revocation still shows up as a 401 on the next upload.
async function stravaAccessRevoked(user, deps) {
    try {
        await deps.strava.getAthlete(await validAccessToken(user, deps));
        return false;
    } catch (error) {
        if (error.status === 400 || error.status === 401) return true;
        throw error;
    }
}

/// True when every athlete spot Strava allows is taken.
async function stravaSpotsFull(deps) {
    const connected = await User.countDocuments({ strava: { $ne: null } });
    return connected >= (deps.config.stravaAthleteCap ?? 10);
}

/// Routes that need a signed-in user.
function stravaRoutes(deps) {
    const router = express.Router();

    router.post("/connect", async (req, res, next) => {
        try {
            // Reconnecting keeps its own spot; a new athlete needs a free one.
            if (!req.user.strava && await stravaSpotsFull(deps)) {
                return res.status(409).json({ message: "Every Strava spot in the beta is taken. Join the waitlist instead.", full: true });
            }
            const state = crypto.randomBytes(24).toString("base64url");
            const returnTo = req.body?.returnTo === "web" ? "web" : "app";
            await OAuthState.create({ state, userId: req.user._id, returnTo });
            const url = deps.strava.authorizeUrl({ redirectUri: `${deps.config.publicUrl}/api/strava/callback`, state });
            res.json({ url });
        } catch (error) {
            next(error);
        }
    });

    /// Joins the waitlist. Repeating it keeps the original place in line.
    router.post("/waitlist", async (req, res, next) => {
        try {
            if (req.user.strava) return res.status(409).json({ message: "Strava is already connected" });
            const email = typeof req.body?.email === "string" ? req.body.email.trim().slice(0, 254) : "";
            const user = req.user.stravaWaitlist
                ? await User.findByIdAndUpdate(req.user._id, { $set: { "stravaWaitlist.email": email || req.user.stravaWaitlist.email } }, { new: true })
                : await User.findByIdAndUpdate(req.user._id, { $set: { stravaWaitlist: { requestedAt: new Date(), email } } }, { new: true });
            res.json({ user: userView(user, { stravaFull: await stravaSpotsFull(deps) }) });
        } catch (error) {
            next(error);
        }
    });

    router.delete("/", async (req, res, next) => {
        try {
            await disconnectStrava(req.user, deps);
            res.status(204).end();
        } catch (error) {
            next(error);
        }
    });

    return router;
}

/// Routes Strava calls, which carry no TrainPane token.
function stravaPublicRoutes(deps) {
    const router = express.Router();
    router.get("/callback", async (req, res) => {
        const { code, state, scope, error } = req.query;
        const pending = state ? await OAuthState.findOneAndDelete({ state: String(state) }) : null;
        // Back to whichever started the connect: the app, or the account page. A state
        // that expired could have been either, so it goes to the app as before.
        const destination = pending?.returnTo === "web" ? deps.config.webAccountUrl : deps.config.appRedirect;
        const backToApp = (res, status) => res.redirect(302, `${destination}?${new URLSearchParams({ status })}`);
        if (!pending) return backToApp(res, "expired");
        if (error) return backToApp(res, "denied");
        // The athlete can untick "upload activities" on Strava's consent page.
        const granted = String(scope || "").split(",");
        if (!granted.includes("activity:write")) return backToApp(res, "missing_scope");

        try {
            const token = await deps.strava.exchangeCode(String(code));
            const athlete = token.athlete || {};
            const owner = await User.findOne({ "strava.athleteId": athlete.id, _id: { $ne: pending.userId } });
            if (owner) return backToApp(res, "athlete_in_use");

            await User.updateOne(
                { _id: pending.userId },
                {
                    $set: {
                        strava: {
                            athleteId: athlete.id,
                            athleteName: [athlete.firstname, athlete.lastname].filter(Boolean).join(" "),
                            accessToken: deps.sealer.seal(token.access_token),
                            refreshToken: deps.sealer.seal(token.refresh_token),
                            expiresAt: token.expires_at,
                            scope: granted.join(","),
                            connectedAt: new Date(),
                        },
                    },
                    // Connected: no longer waiting.
                    $unset: { stravaWaitlist: 1 },
                }
            );
            backToApp(res, "connected");
        } catch (exchangeError) {
            console.error(`Strava code exchange failed: ${exchangeError.message}`);
            backToApp(res, "error");
        }
    });

    // Subscription check when the webhook is registered (POST /push_subscriptions).
    router.get("/webhook", (req, res) => {
        if (req.query["hub.mode"] === "subscribe" && req.query["hub.verify_token"] === deps.config.strava.webhookVerifyToken) {
            return res.json({ "hub.challenge": req.query["hub.challenge"] });
        }
        res.status(403).end();
    });

    // Strava wants a 200 within two seconds, so this only does quick database work.
    router.post("/webhook", async (req, res) => {
        const { object_type, aspect_type, owner_id, object_id, updates } = req.body || {};
        try {
            // The athlete revoked TrainPane on strava.com: drop their tokens (API
            // agreement: honour deauthorization).
            // The webhook is unsigned, so Strava is asked first (stravaAccessRevoked).
            if (object_type === "athlete" && updates?.authorized === "false") {
                const user = await User.findOne({ "strava.athleteId": owner_id });
                if (user && await stravaAccessRevoked(user, deps)) {
                    await User.updateOne({ _id: user._id }, { $set: { strava: null } });
                    await forgetStravaIds(user._id);
                } else if (user) {
                    console.warn(`Ignored a Strava deauthorization for athlete ${owner_id}: their token still works`);
                }
            }
            // An activity TrainPane uploaded was deleted on Strava: forget its id. Only the
            // owner's workouts are touched, so a forged event can at most drop one View on
            // Strava link (the app has no activity:read scope to check with Strava).
            if (object_type === "activity" && aspect_type === "delete") {
                const user = await User.findOne({ "strava.athleteId": owner_id }, { _id: 1 });
                if (user) {
                    await WorkoutJob.updateMany({ userId: user._id, stravaActivityId: object_id }, { $unset: { stravaActivityId: 1 } });
                }
            }
        } catch (error) {
            console.error(`Strava webhook handling failed: ${error.message}`);
        }
        res.status(200).end();
    });

    return router;
}

module.exports = { stravaRoutes, stravaPublicRoutes, disconnectStrava, stravaSpotsFull };
