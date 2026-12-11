// The Express app, built from its dependencies so tests can pass fakes for Authgear and
// Strava. `server.js` wires the real ones.

const express = require("express");
const { requireUser } = require("./auth");
const { cors } = require("./cors");
const { adminRoutes } = require("./routes/admin");
const { betaRoutes } = require("./routes/beta");
const { billingRoutes, stripeWebhook } = require("./routes/billing");
const { crashReportRoutes } = require("./routes/crashReports");
const { deviceReportRoutes } = require("./routes/deviceReports");
const { meRoutes } = require("./routes/me");
const { stravaRoutes, stravaPublicRoutes } = require("./routes/strava");
const { territoryRoutes } = require("./routes/territory");
const { usageRoutes } = require("./routes/usage");
const { workoutRoutes } = require("./routes/workouts");

/// deps: { config, verify(token) → { sub }, strava, sealer, stripe?, now? }
function createApp(deps) {
    const app = express();
    app.disable("x-powered-by");
    // Ahead of the 1 MB parser below: crash reports carry a session log and are bigger.
    app.use("/api/crash-reports", crashReportRoutes(deps));
    // The app sends no Origin; the account page on trainpane.com does.
    const signedIn = [cors(deps.config.webOrigins || []), requireUser(deps.verify)];
    // Ahead of it too: a Territory board can be bigger than 1 MB.
    app.use("/api/territory", signedIn, territoryRoutes());
    // Usage counts from opted-in apps: no account, and their own small body limit.
    app.use("/api/usage", usageRoutes());
    // Called by Stripe, and ahead of the JSON parser: the signature covers the raw body.
    if (deps.config.stripe) app.post("/api/stripe/webhook", stripeWebhook(deps));
    // A three-hour workout at the app's 1200 samples is ~126 kb.
    app.use(express.json({ limit: "1mb" }));

    app.get("/health", (req, res) => res.json({ ok: true }));

    // Called by Strava, not the app: no TrainPane token.
    app.use("/api/strava", stravaPublicRoutes(deps));
    // The landing page's signup form: no TrainPane token either.
    app.use("/api/beta-signups", betaRoutes(deps));
    // Other tools of the owner's, with the ADMIN_TOKEN secret instead of a login.
    app.use("/api/admin", adminRoutes(deps));

    app.use("/api/me", signedIn, meRoutes(deps));
    if (deps.config.stripe) app.use("/api/billing", signedIn, billingRoutes(deps));
    app.use("/api/strava", signedIn, stravaRoutes(deps));
    app.use("/api/workouts", signedIn, workoutRoutes(deps));
    app.use("/api/device-reports", signedIn, deviceReportRoutes());

    app.use((req, res) => res.status(404).json({ message: "Not found" }));
    // eslint-disable-next-line no-unused-vars
    app.use((error, req, res, next) => {
        if (error.type === "entity.too.large") return res.status(413).json({ message: "Payload too large" });
        if (error.type === "entity.parse.failed") return res.status(400).json({ message: "Body is not valid JSON" });
        console.error(error);
        res.status(500).json({ message: "Something went wrong" });
    });
    return app;
}

module.exports = { createApp };
