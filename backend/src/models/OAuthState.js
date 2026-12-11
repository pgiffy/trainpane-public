const mongoose = require("mongoose");

// The `state` of one Strava authorize redirect, tying the callback back to the user who
// started it. Single use, and Mongo's TTL index drops it after ten minutes.
const OAuthStateSchema = new mongoose.Schema({
    state: { type: String, required: true, unique: true },
    userId: { type: mongoose.Schema.Types.ObjectId, ref: "User", required: true },
    // Where the callback sends the athlete: the app's URL scheme, or the account page.
    returnTo: { type: String, enum: ["app", "web"], default: "app" },
    createdAt: { type: Date, default: Date.now, expires: 600 },
});

module.exports = mongoose.models.OAuthState || mongoose.model("OAuthState", OAuthStateSchema);
