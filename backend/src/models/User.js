const mongoose = require("mongoose");

// One TrainPane account per Authgear user. Strava is a connection on the account, not
// the login, so the account survives disconnecting it.
const StravaConnectionSchema = new mongoose.Schema(
    {
        athleteId: { type: Number, required: true },
        athleteName: { type: String, default: "" },
        // Sealed with TOKEN_ENCRYPTION_KEY (see src/crypto.js).
        accessToken: { type: String, required: true },
        refreshToken: { type: String, required: true },
        // Unix seconds, as Strava reports it.
        expiresAt: { type: Number, required: true },
        scope: { type: String, default: "" },
        connectedAt: { type: Date, default: Date.now },
    },
    { _id: false }
);

// The athlete's own webhook (src/webhook.js). The password is sealed like Strava tokens.
const WebhookSchema = new mongoose.Schema(
    {
        url: { type: String, required: true },
        username: { type: String, default: "" },
        password: { type: String, default: "" },
        createdAt: { type: Date, default: Date.now },
    },
    { _id: false }
);

// The athlete's FTP, as the app's last FTP test worked it out.
const FtpSchema = new mongoose.Schema(
    {
        watts: { type: Number, required: true },
        test: { type: String, enum: ["ramp", "twentyMinute"], required: true },
        measuredAt: { type: Date, default: Date.now },
    },
    { _id: false }
);

// The paid subscription, mirrored from Stripe. `status` is Stripe's own: active, past_due,
// canceled, unpaid, incomplete, incomplete_expired, trialing or paused.
const SubscriptionSchema = new mongoose.Schema(
    {
        id: { type: String, required: true },
        status: { type: String, required: true },
        priceId: { type: String, default: "" },
        currentPeriodEnd: { type: Date, default: null },
        cancelAtPeriodEnd: { type: Boolean, default: false },
        updatedAt: { type: Date, default: Date.now },
    },
    { _id: false }
);

const UserSchema = new mongoose.Schema(
    {
        authgearId: { type: String, required: true, unique: true },
        strava: { type: StravaConnectionSchema, default: null },
        webhook: { type: WebhookSchema, default: null },
        ftp: { type: FtpSchema, default: null },
        // Asked for a Strava connection while every athlete spot was taken. Query the
        // users with this set to see who's waiting, in order. Cleared when they connect.
        stravaWaitlist: {
            type: new mongoose.Schema({ requestedAt: { type: Date, default: Date.now }, email: { type: String, default: "" } }, { _id: false }),
            default: null,
        },
        // Set by hand to give one account a longer (or shorter) trial; otherwise the trial
        // is worked out from createdAt (src/billing.js).
        trialEndsAt: { type: Date, default: null },
        // The account's Stripe customer, made the first time they open Checkout.
        stripeCustomerId: { type: String, default: null },
        // The Stripe subscription as of its last webhook, re-read from Stripe each time.
        subscription: { type: SubscriptionSchema, default: null },
    },
    { timestamps: true }
);

// One TrainPane account per Strava athlete; the webhook routes athlete events by this.
UserSchema.index({ "strava.athleteId": 1 }, { unique: true, partialFilterExpression: { "strava.athleteId": { $exists: true } } });
// Stripe's webhooks name the customer; this finds the account.
UserSchema.index({ stripeCustomerId: 1 }, { unique: true, partialFilterExpression: { stripeCustomerId: { $type: "string" } } });

module.exports = mongoose.models.User || mongoose.model("User", UserSchema);
