// The signed-in user's own account.

const express = require("express");
const User = require("../models/User");
const WorkoutJob = require("../models/WorkoutJob");
const CrashReport = require("../models/CrashReport");
const TerritoryBoard = require("../models/TerritoryBoard");
const DeviceReport = require("../models/DeviceReport");
const { userView } = require("../views");
const { entitlement } = require("../billing");
const { disconnectStrava, stravaSpotsFull } = require("./strava");
const { deliver, payloadFor, invalidUrlReason, assertPublicHost, WebhookError } = require("../webhook");

function meRoutes(deps) {
    const router = express.Router();

    router.get("/", async (req, res, next) => {
        try {
            const stravaFull = !req.user.strava && await stravaSpotsFull(deps);
            const billing = entitlement(req.user, deps.config, deps.now?.() ?? Date.now());
            res.json({ user: userView(req.user, { stravaFull, billing }) });
        } catch (error) {
            next(error);
        }
    });

    /// Sets the webhook. An omitted password keeps the saved one, so the form can be
    /// resubmitted without retyping it; an empty string clears it.
    router.put("/webhook", async (req, res, next) => {
        try {
            const { url, username, password } = req.body || {};
            const reason = invalidUrlReason(url);
            if (reason) return res.status(400).json({ message: reason });
            if (username !== undefined && (typeof username !== "string" || username.length > 200 || username.includes(":"))) {
                return res.status(400).json({ message: "The username can't contain a colon" });
            }
            if (password !== undefined && (typeof password !== "string" || password.length > 500)) {
                return res.status(400).json({ message: "The password is too long" });
            }
            try {
                await assertPublicHost(new URL(url.trim()).hostname, deps.resolveHost);
            } catch (error) {
                return res.status(400).json({ message: error.message });
            }
            const kept = req.user.webhook?.password || "";
            const webhook = {
                url: url.trim(),
                username: (username || "").trim(),
                password: password === undefined ? kept : password ? deps.sealer.seal(password) : "",
                createdAt: new Date(),
            };
            const user = await User.findByIdAndUpdate(req.user._id, { $set: { webhook } }, { new: true });
            res.json({ user: userView(user) });
        } catch (error) {
            next(error);
        }
    });

    router.delete("/webhook", async (req, res, next) => {
        try {
            const user = await User.findByIdAndUpdate(req.user._id, { $set: { webhook: null } }, { new: true });
            res.json({ user: userView(user) });
        } catch (error) {
            next(error);
        }
    });

    /// Stores the FTP an FTP test in the app came to, replacing the last one.
    router.put("/ftp", async (req, res, next) => {
        try {
            const { watts, test } = req.body || {};
            if (!Number.isInteger(watts) || watts < 30 || watts > 2000) {
                return res.status(400).json({ message: "FTP must be a whole number of watts from 30 to 2000" });
            }
            if (test !== "ramp" && test !== "twentyMinute") {
                return res.status(400).json({ message: "test must be \"ramp\" or \"twentyMinute\"" });
            }
            const ftp = { watts, test, measuredAt: new Date() };
            const user = await User.findByIdAndUpdate(req.user._id, { $set: { ftp } }, { new: true });
            res.json({ user: userView(user) });
        } catch (error) {
            next(error);
        }
    });

    /// Sends a sample workout to the saved webhook and reports what it answered.
    router.post("/webhook/test", async (req, res, next) => {
        try {
            if (!req.user.webhook) return res.status(409).json({ message: "Set up a webhook first" });
            const now = new Date();
            const sample = {
                _id: "test",
                workoutId: "00000000-0000-4000-8000-000000000000",
                name: "TrainPane test workout",
                sport_type: "VirtualRide",
                start_date_local: now.toISOString().slice(0, 19),
                start_date_utc: now.toISOString(),
                elapsed_time: 60,
                moving_time: 60,
                distance: 500,
                trainer: true,
                description: "A test from your TrainPane account page.",
                summary: {},
                samples: [{ t: 0, power_watts: 150, heart_rate_bpm: 120, cadence_rpm: 85 }, { t: 60, power_watts: 160, heart_rate_bpm: 125, cadence_rpm: 88 }],
                status: "skipped",
            };
            try {
                await deliver(req.user.webhook, payloadFor(sample, { test: true }), deps);
            } catch (error) {
                if (error instanceof WebhookError) return res.status(502).json({ message: error.message });
                throw error;
            }
            res.json({ ok: true });
        } catch (error) {
            next(error);
        }
    });

    /// Deletes everything TrainPane holds for the user: the Strava connection (revoked at
    /// Strava too), every workout, their crash reports, their Territory board, and the account. The Authgear login itself is
    /// deleted from Authgear's own settings page. Their Stripe customer goes first, which
    /// cancels any subscription at once, so a deleted account is never charged again.
    router.delete("/", async (req, res, next) => {
        try {
            if (req.user.stripeCustomerId && deps.stripe) {
                await deps.stripe.deleteCustomer(req.user.stripeCustomerId).catch((error) => {
                    // Already gone at Stripe (deleted in the Dashboard) is fine.
                    if (error.status !== 404) throw error;
                });
            }
            await disconnectStrava(req.user, deps);
            await WorkoutJob.deleteMany({ userId: req.user._id });
            await CrashReport.deleteMany({ userId: req.user._id });
            await TerritoryBoard.deleteMany({ userId: req.user._id });
            await DeviceReport.deleteMany({ userId: req.user._id });
            await User.deleteOne({ _id: req.user._id });
            res.status(204).end();
        } catch (error) {
            next(error);
        }
    });

    return router;
}

module.exports = { meRoutes };
