const mongoose = require("mongoose");

// One hourly batch of usage counts from an app whose athlete opted in
// (docs/hardware-and-usage-data.md, part 2; built by core/src/usage.rs). Keyed by a random
// install ID, never the account, and deleted automatically after 90 days.
const UsageBatchSchema = new mongoose.Schema({
    installId: { type: String, required: true, index: true },
    appVersion: { type: String, default: "" },
    os: { type: String, default: "" },
    cpu: { type: String, default: "" },
    launches: { type: Number, default: 0 },
    panels: { type: mongoose.Schema.Types.Mixed, default: {} },
    workouts: { type: [mongoose.Schema.Types.Mixed], default: [] },
    pushes: { type: [mongoose.Schema.Types.Mixed], default: [] },
    updates: { type: [mongoose.Schema.Types.Mixed], default: [] },
    problems: { type: mongoose.Schema.Types.Mixed, default: {} },
    landscape: { type: mongoose.Schema.Types.Mixed, default: {} },
    onboarding: { type: mongoose.Schema.Types.Mixed, default: {} },
    createdAt: { type: Date, default: Date.now, expires: 90 * 24 * 60 * 60 },
});

module.exports = mongoose.models.UsageBatch || mongoose.model("UsageBatch", UsageBatchSchema);
