// Reads the beta signups from the landing page's form, newest first.
//
//   MONGODB_URI=… node scripts/beta-signups.js
//
// MONGODB_URI is the production one from Render (or backend/.env for a local database).

require("dotenv").config();
const mongoose = require("mongoose");
const BetaSignup = require("../src/models/BetaSignup");

async function main() {
    if (!process.env.MONGODB_URI) throw new Error("Set MONGODB_URI");
    await mongoose.connect(process.env.MONGODB_URI);
    const signups = await BetaSignup.find().sort({ createdAt: -1 });
    if (signups.length === 0) console.log("No beta signups.");
    for (const s of signups) {
        const invited = s.invitedAt ? `invited ${s.invitedAt.toISOString().slice(0, 10)}` : "not invited";
        console.log(`${s.createdAt.toISOString()}  ${s.platform.padEnd(7)}  ${s.email}${s.name ? ` (${s.name})` : ""}  ${invited}`);
        if (s.equipment) console.log(`    ${s.equipment}`);
    }
    console.log(`${signups.length} total, ${signups.filter((s) => !s.invitedAt).length} not invited`);
}

main()
    .catch((error) => {
        console.error(error.message);
        process.exitCode = 1;
    })
    .finally(() => mongoose.disconnect());
