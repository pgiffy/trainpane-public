// Crash reports from the app, sent only when the athlete says yes after a crash. Signed
// in or not: a signed-in report is tied to the account so it is deleted with it.

const express = require("express");
const CrashReport = require("../models/CrashReport");
const User = require("../models/User");

const text = (value, max) => (typeof value === "string" ? value.slice(0, max) : "");

function crashReportRoutes(deps) {
    const router = express.Router();
    // Its own parser: a report and a session log are larger than any other request.
    router.use(express.json({ limit: "2mb" }));

    router.post("/", async (req, res, next) => {
        try {
            const body = req.body || {};
            if (typeof body.report !== "string" || !body.report.trim()) {
                return res.status(400).json({ message: "report is required" });
            }
            let userId;
            const header = req.headers.authorization || "";
            if (header.startsWith("Bearer ")) {
                let claims;
                try {
                    claims = await deps.verify(header.slice("Bearer ".length));
                } catch {
                    return res.status(401).json({ message: "Invalid or expired token" });
                }
                // Never creates an account: a crash report alone isn't a sign-up.
                userId = (await User.findOne({ authgearId: claims.sub }, { _id: 1 }))?._id;
            }
            const report = await CrashReport.create({
                userId,
                appVersion: text(body.app_version, 40),
                build: text(body.build, 40),
                macos: text(body.macos, 120),
                reportName: text(body.report_name, 200),
                report: text(body.report, 1_000_000),
                log: text(body.log, 700_000),
                note: text(body.note, 1000),
            });
            res.status(201).json({ id: String(report._id) });
        } catch (error) {
            next(error);
        }
    });

    return router;
}

module.exports = { crashReportRoutes };
