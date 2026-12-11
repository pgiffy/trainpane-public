// Every setting comes from the environment (a `.env` file locally, the host's secret
// store in production). See `.env.example` for what each one is.

function required(name) {
    // Trimmed: a value pasted into the host's dashboard can carry a stray space, and a
    // space before PUBLIC_URL makes Strava reject the redirect_uri.
    const value = process.env[name]?.trim();
    if (!value) throw new Error(`${name} is not set — see backend/.env.example`);
    return value;
}

function loadConfig() {
    return {
        port: Number(process.env.PORT || 4000),
        mongoUri: required("MONGODB_URI"),
        // Where this API is reachable from the outside; Strava redirects back to it.
        publicUrl: required("PUBLIC_URL").replace(/\/$/, ""),
        authgear: {
            // e.g. https://trainpane.authgear.cloud — a project of its own, not the
            // personal site's, so product users never mix with that login.
            endpoint: required("AUTHGEAR_ENDPOINT").replace(/\/$/, ""),
        },
        strava: {
            clientId: required("STRAVA_CLIENT_ID"),
            clientSecret: required("STRAVA_CLIENT_SECRET"),
            webhookVerifyToken: required("STRAVA_WEBHOOK_VERIFY_TOKEN"),
        },
        // Where the Strava connect flow ends: the app's custom scheme, caught by its
        // ASWebAuthenticationSession.
        appRedirect: process.env.APP_STRAVA_REDIRECT || "trainpane://strava",
        // How many athletes Strava lets the app connect (10 until Strava's review raises
        // it). At the cap, Connect Strava becomes a waitlist button.
        stravaAthleteCap: Number(process.env.STRAVA_ATHLETE_CAP || 10),
        // Where the Strava connect flow ends when it was started from the account page.
        webAccountUrl: (process.env.WEB_ACCOUNT_URL || "https://trainpane.com/account/").trim(),
        // trainpane.com's origins, allowed to call the API from a browser: the beta
        // signup form and the account page.
        webOrigins: (process.env.WEB_ORIGINS || "https://trainpane.com,https://www.trainpane.com")
            .split(",").map((origin) => origin.trim().replace(/\/$/, "")).filter(Boolean),
        tokenEncryptionKey: required("TOKEN_ENCRYPTION_KEY"),
        // The shared secret for /api/admin. Optional: without it those routes don't exist.
        adminToken: process.env.ADMIN_TOKEN?.trim() || null,
        // The free trial: 30 days from the account's creation, but never ending before
        // TRIAL_STARTS_AT + 30 days, so accounts made before the trial shipped get their
        // full 30 days from launch.
        trial: {
            days: Number(process.env.TRIAL_DAYS || 30),
            startsAt: process.env.TRIAL_STARTS_AT ? new Date(process.env.TRIAL_STARTS_AT) : null,
        },
        // Accounts that never need to pay, by Authgear user ID (the portal's Users page),
        // comma-separated: the owner's own, and any given away.
        freeAccounts: new Set((process.env.FREE_ACCOUNTS || "").split(",").map((id) => id.trim()).filter(Boolean)),
        // Stripe, for the subscription after the trial. Optional: without all three the
        // billing routes don't exist and every account counts as trialing or expired.
        stripe: stripeConfig(),
    };
}

function stripeConfig() {
    const secretKey = process.env.STRIPE_SECRET_KEY?.trim();
    const webhookSecret = process.env.STRIPE_WEBHOOK_SECRET?.trim();
    const priceId = process.env.STRIPE_PRICE_ID?.trim();
    if (!secretKey || !webhookSecret || !priceId) return null;
    return {
        secretKey,
        webhookSecret,
        priceId,
        // Where Checkout and the customer portal send people back to.
        returnUrl: (process.env.BILLING_RETURN_URL || "https://trainpane.com/account/").trim(),
    };
}

module.exports = { loadConfig };
