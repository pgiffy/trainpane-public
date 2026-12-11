// Reads crash reports sent from the app.
//
//   MONGODB_URI=… node scripts/crash-reports.js          the latest 20
//   MONGODB_URI=… node scripts/crash-reports.js <id>     saves that report's .ips and log
//
// MONGODB_URI is the production one from Render (or backend/.env for a local database).

require("dotenv").config();
const fs = require("fs");
const mongoose = require("mongoose");
const CrashReport = require("../src/models/CrashReport");

async function main() {
    if (!process.env.MONGODB_URI) throw new Error("Set MONGODB_URI");
    await mongoose.connect(process.env.MONGODB_URI);
    const id = process.argv[2];
    if (!id) {
        const reports = await CrashReport.find({}, { report: 0, log: 0 }).sort({ createdAt: -1 }).limit(20);
        if (reports.length === 0) console.log("No crash reports.");
        for (const r of reports) {
            const who = r.userId ? `user ${r.userId}` : "signed out";
            console.log(`${r._id}  ${r.createdAt.toISOString()}  ${r.appVersion} (${r.build})  ${r.macos}  ${who}`);
            if (r.note) console.log(`    "${r.note}"`);
        }
    } else {
        const r = await CrashReport.findById(id);
        if (!r) throw new Error(`No crash report ${id}`);
        const base = `crash-${r.createdAt.toISOString().slice(0, 19).replace(/:/g, "-")}`;
        fs.writeFileSync(`${base}.ips`, r.report);
        fs.writeFileSync(`${base}.log`, r.log);
        console.log(`Saved ${base}.ips and ${base}.log${r.note ? `\nNote: ${r.note}` : ""}`);
    }
    await mongoose.disconnect();
}

main().catch((error) => {
    console.error(error.message);
    process.exit(1);
});
