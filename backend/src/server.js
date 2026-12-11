require("dotenv").config();

const mongoose = require("mongoose");
const { loadConfig } = require("./config");
const { createApp } = require("./app");
const { authgearVerifier } = require("./auth");
const { createSealer } = require("./crypto");
const { createStravaClient } = require("./strava");
const { createStripeClient } = require("./stripe");
const { createRateBudget } = require("./rateLimit");
const { createWorker } = require("./worker");
const { startWeeklySummary } = require("./hardware");

async function main() {
    const config = loadConfig();
    await mongoose.connect(config.mongoUri);

    const deps = {
        config,
        verify: authgearVerifier(config.authgear.endpoint),
        strava: createStravaClient({ ...config.strava, budget: createRateBudget() }),
        sealer: createSealer(config.tokenEncryptionKey),
        stripe: config.stripe ? createStripeClient({ secretKey: config.stripe.secretKey }) : null,
    };
    createApp(deps).listen(config.port, () => console.log(`TrainPane API on :${config.port}`));
    createWorker(deps).start();
    startWeeklySummary();
}

main().catch((error) => {
    console.error(error);
    process.exit(1);
});
