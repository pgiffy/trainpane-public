// Totals of the equipment reports (docs/hardware-and-usage-data.md, part 1), per device
// model, firmware and role: how many reports and athletes, how many marked it worked or
// not, and drops per hour connected. They feed the supported hardware list; they never
// say who reported what. Computed once a week and kept, so the list can be judged against
// a threshold (still to be decided) and compared week to week.

const mongoose = require("mongoose");
const DeviceReport = require("./models/DeviceReport");

const WEEK_MS = 7 * 24 * 60 * 60 * 1000;
const CHECK_EVERY_MS = 60 * 60 * 1000;

const HardwareSummarySchema = new mongoose.Schema({
    createdAt: { type: Date, default: Date.now, index: true },
    reports: { type: Number, default: 0 },
    rows: { type: [mongoose.Schema.Types.Mixed], default: [] },
});
const HardwareSummary = mongoose.models.HardwareSummary || mongoose.model("HardwareSummary", HardwareSummarySchema);

/// Every report so far, totalled by maker, model, firmware and role, most-reported first.
/// A device that didn't say its model is counted under its advertised name.
async function summarizeHardware() {
    const rows = await DeviceReport.aggregate([
        { $unwind: "$devices" },
        { $unwind: "$devices.roles" },
        {
            $group: {
                _id: {
                    manufacturer: { $ifNull: ["$devices.manufacturer", ""] },
                    model: { $ifNull: ["$devices.model", "$devices.name"] },
                    firmware: { $ifNull: ["$devices.firmware", ""] },
                    role: "$devices.roles",
                },
                reports: { $sum: 1 },
                athletes: { $addToSet: "$userId" },
                worked: { $sum: { $cond: [{ $eq: ["$devices.worked", true] }, 1, 0] } },
                failed: { $sum: { $cond: [{ $eq: ["$devices.worked", false] }, 1, 0] } },
                drops: { $sum: "$devices.drops" },
                seconds: { $sum: "$devices.secondsConnected" },
            },
        },
        {
            $project: {
                _id: 0,
                manufacturer: "$_id.manufacturer",
                model: "$_id.model",
                firmware: "$_id.firmware",
                role: "$_id.role",
                reports: 1,
                athletes: { $size: "$athletes" },
                worked: 1,
                failed: 1,
                dropsPerHour: {
                    $cond: [{ $gt: ["$seconds", 0] }, { $round: [{ $divide: ["$drops", { $divide: ["$seconds", 3600] }] }, 2] }, 0],
                },
            },
        },
        { $sort: { reports: -1, model: 1, firmware: 1, role: 1 } },
    ]);
    return { reports: await DeviceReport.countDocuments(), rows };
}

/// Keeps a new summary when the last is a week old (or there is none).
async function saveWeeklySummary(now = Date.now()) {
    const last = await HardwareSummary.findOne().sort({ createdAt: -1 });
    if (last && now - last.createdAt.getTime() < WEEK_MS) return null;
    const summary = await summarizeHardware();
    return HardwareSummary.create({ ...summary, createdAt: new Date(now) });
}

/// Checks hourly, in the API process, whether a weekly summary is due.
function startWeeklySummary() {
    const run = () => saveWeeklySummary().catch((error) => console.error("Hardware summary failed:", error.message));
    run();
    return setInterval(run, CHECK_EVERY_MS).unref();
}

module.exports = { summarizeHardware, saveWeeklySummary, startWeeklySummary, HardwareSummary };
