const mongoose = require("mongoose");

// A macOS crash report the athlete chose to send from the app, with the log of the
// session that crashed. Kept 90 days (Mongo's TTL index), and deleted with the account
// when it was sent signed in.
const CrashReportSchema = new mongoose.Schema({
    userId: { type: mongoose.Schema.Types.ObjectId, ref: "User", index: true },
    appVersion: { type: String, default: "" },
    build: { type: String, default: "" },
    macos: { type: String, default: "" },
    reportName: { type: String, default: "" },
    report: { type: String, required: true },
    log: { type: String, default: "" },
    note: { type: String, default: "" },
    createdAt: { type: Date, default: Date.now, expires: 90 * 24 * 60 * 60 },
});

module.exports = mongoose.models.CrashReport || mongoose.model("CrashReport", CrashReportSchema);
