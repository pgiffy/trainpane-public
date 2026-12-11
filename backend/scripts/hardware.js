// Prints the equipment report totals behind the supported hardware list.
//
//   MONGODB_URI=… node scripts/hardware.js          totals from every report, now
//   MONGODB_URI=… node scripts/hardware.js weekly   the weekly summaries kept so far
//
// MONGODB_URI is the production one from Render (or backend/.env for a local database).

require("dotenv").config();
const mongoose = require("mongoose");
const { summarizeHardware, HardwareSummary } = require("../src/hardware");

function print(rows) {
    if (rows.length === 0) return console.log("No equipment reports yet.");
    console.table(rows.map((r) => ({
        device: [r.manufacturer, r.model].filter(Boolean).join(" "),
        firmware: r.firmware,
        role: r.role,
        reports: r.reports,
        athletes: r.athletes,
        "✓": r.worked,
        "✕": r.failed,
        "drops/h": r.dropsPerHour,
    })));
}

async function main() {
    if (!process.env.MONGODB_URI) throw new Error("Set MONGODB_URI");
    await mongoose.connect(process.env.MONGODB_URI);
    if (process.argv[2] === "weekly") {
        const weeks = await HardwareSummary.find().sort({ createdAt: -1 }).limit(8);
        if (weeks.length === 0) console.log("No weekly summaries yet.");
        for (const week of weeks) {
            console.log(`\n${week.createdAt.toISOString().slice(0, 10)}: ${week.reports} reports`);
            print(week.rows);
        }
    } else {
        const summary = await summarizeHardware();
        console.log(`${summary.reports} reports`);
        print(summary.rows);
    }
    await mongoose.disconnect();
}

main().catch((error) => {
    console.error(error.message);
    process.exit(1);
});
