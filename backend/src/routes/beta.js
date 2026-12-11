// The landing page's beta signup form. Public: no TrainPane token, and answered for any
// email, new or already on the list, so the form never tells anyone who has signed up.

const express = require("express");
const BetaSignup = require("../models/BetaSignup");
const { cors } = require("../cors");

const EMAIL = /^[^\s@]+@[^\s@]+\.[^\s@]+$/;
const PLATFORMS = ["macos", "windows"];

/// The reason a signup is refused, or null when it is usable.
function invalidReason(body) {
    if (!body || typeof body !== "object") return "Body must be a JSON object";
    if (typeof body.email !== "string" || body.email.length > 254 || !EMAIL.test(body.email.trim())) return "Enter a valid email address";
    if (!PLATFORMS.includes(body.platform)) return "Choose macOS or Windows";
    if (body.name !== undefined && (typeof body.name !== "string" || body.name.length > 100)) return "Name is too long";
    if (body.equipment !== undefined && (typeof body.equipment !== "string" || body.equipment.length > 500)) return "Equipment is too long";
    return null;
}

function betaRoutes(deps) {
    const router = express.Router();
    router.use(cors(deps.config.webOrigins || []));

    router.post("/", async (req, res, next) => {
        try {
            // A field people never see: anything that fills it in is a bot. It gets the
            // same answer as everyone else and nothing is stored.
            if (req.body?.website) return res.status(201).json({ ok: true });
            const reason = invalidReason(req.body);
            if (reason) return res.status(400).json({ message: reason });
            const email = req.body.email.trim().toLowerCase();
            await BetaSignup.updateOne(
                { email },
                {
                    $setOnInsert: { email },
                    // A second signup from the same address updates what they told us.
                    $set: {
                        name: (req.body.name || "").trim(),
                        platform: req.body.platform,
                        equipment: (req.body.equipment || "").trim(),
                    },
                },
                { upsert: true }
            );
            res.status(201).json({ ok: true });
        } catch (error) {
            next(error);
        }
    });

    return router;
}

module.exports = { betaRoutes };
