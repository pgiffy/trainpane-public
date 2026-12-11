const mongoose = require("mongoose");

// Someone who asked to join the beta from the landing page. Invites are sent by hand,
// so this is a list to read, not an account: it holds no login and no Strava data.
const BetaSignupSchema = new mongoose.Schema(
    {
        email: { type: String, required: true, unique: true, lowercase: true, trim: true },
        name: { type: String, default: "" },
        platform: { type: String, enum: ["macos", "windows"], required: true },
        // Free text: the trainer, treadmill or heart-rate strap they would use.
        equipment: { type: String, default: "" },
        invitedAt: { type: Date },
    },
    { timestamps: true }
);

module.exports = mongoose.models.BetaSignup || mongoose.model("BetaSignup", BetaSignupSchema);
