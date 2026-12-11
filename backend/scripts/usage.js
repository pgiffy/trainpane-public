// Sums the usage batches from opted-in apps (src/routes/usage.js) over the last N days.
//
//   MONGODB_URI=… node scripts/usage.js        the last 7 days
//   MONGODB_URI=… node scripts/usage.js 30     the last 30 (batches are kept 90)
//
// MONGODB_URI is the production one from Render (or backend/.env for a local database).

require("dotenv").config();
const mongoose = require("mongoose");
const UsageBatch = require("../src/models/UsageBatch");

const add = (into, key, value = 1) => { into[key] = (into[key] || 0) + value; };

async function main() {
    if (!process.env.MONGODB_URI) throw new Error("Set MONGODB_URI");
    await mongoose.connect(process.env.MONGODB_URI);
    const days = Number(process.argv[2]) || 7;
    const batches = await UsageBatch.find({ createdAt: { $gte: new Date(Date.now() - days * 86_400_000) } }).lean();
    const installs = new Set(batches.map((b) => b.installId));
    const versions = {}, systems = {}, panels = {}, outcomes = {}, features = {}, pushes = {}, problems = {}, onboarding = {};
    let launches = 0, workouts = 0, frames = 0, over20 = 0, over33 = 0, finished = 0;
    const updates = [];
    for (const b of batches) {
        launches += b.launches || 0;
        add(versions, b.appVersion || "?", b.launches || 0);
        add(systems, `${b.os} ${b.cpu}`.trim(), b.launches || 0);
        for (const [panel, seconds] of Object.entries(b.panels || {})) add(panels, panel, Math.round(seconds / 60));
        for (const w of b.workouts || []) {
            workouts += 1;
            add(outcomes, `${w.kind} ${w.outcome}`);
            for (const f of ["plan", "erg", "gearing", "overlay", "stepChime"]) if (w[f]) add(features, f);
        }
        for (const p of b.pushes || []) add(pushes, p.code);
        for (const u of b.updates || []) updates.push(`${u.from} → ${u.to} ${u.ok ? "ok" : "failed"}`);
        for (const [key, count] of Object.entries(b.problems || {})) add(problems, key, count);
        frames += b.landscape?.frames || 0;
        over20 += b.landscape?.framesOver20ms || 0;
        over33 += b.landscape?.framesOver33ms || 0;
        for (const [step, count] of Object.entries(b.onboarding?.furthest || {})) add(onboarding, step, count);
        finished += b.onboarding?.finished || 0;
    }
    const show = (title, object) => {
        console.log(`\n${title}`);
        const rows = Object.entries(object).sort((a, b) => b[1] - a[1]);
        if (rows.length === 0) console.log("  none");
        for (const [key, value] of rows) console.log(`  ${String(value).padStart(6)}  ${key}`);
    };
    console.log(`Last ${days} days: ${installs.size} installs, ${launches} launches, ${workouts} workouts, ${batches.length} batches`);
    show("Launches by version", versions);
    show("Launches by system", systems);
    show("Panel minutes", panels);
    show("Workouts by kind and outcome", outcomes);
    show("Workouts using", features);
    show("Push outcomes", pushes);
    show("Warnings and errors", problems);
    show("First-run setup, furthest step", onboarding);
    console.log(`  ${finished} finished`);
    console.log(`\nLandscape: ${frames} frames, ${frames ? ((100 * over20) / frames).toFixed(2) : 0}% over 20 ms, ${frames ? ((100 * over33) / frames).toFixed(2) : 0}% over 33 ms`);
    console.log(`\nUpdates\n  ${updates.length ? updates.join("\n  ") : "none"}`);
    await mongoose.disconnect();
}

main().catch((error) => {
    console.error(error.message);
    process.exit(1);
});
