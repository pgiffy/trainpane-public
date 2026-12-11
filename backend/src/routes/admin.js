// Admin reads for tools outside TrainPane, behind one shared secret (ADMIN_TOKEN) rather
// than an Authgear login. No CORS: callers are servers, and a browser page would have to
// carry the secret. Unset, every admin route answers 404, as though it did not exist.

const crypto = require("crypto");
const express = require("express");
const mongoose = require("mongoose");
const BetaSignup = require("../models/BetaSignup");
const { buildMetrics } = require("../metrics");

/// Compared as hashes so neither the length nor the contents leak through timing.
function sameSecret(given, expected) {
    const digest = (value) => crypto.createHash("sha256").update(value).digest();
    return crypto.timingSafeEqual(digest(given), digest(expected));
}

function requireAdmin(token) {
    return (req, res, next) => {
        if (!token) return res.status(404).json({ message: "Not found" });
        const match = /^Bearer (.+)$/.exec(req.get("Authorization") || "");
        if (!match || !sameSecret(match[1], token)) return res.status(401).json({ message: "Unauthorized" });
        next();
    };
}

function signupJson(s) {
    return {
        id: s._id.toString(),
        email: s.email,
        name: s.name,
        platform: s.platform,
        equipment: s.equipment,
        invitedAt: s.invitedAt ?? null,
        createdAt: s.createdAt,
        updatedAt: s.updatedAt,
    };
}

function adminRoutes(deps) {
    const router = express.Router();
    router.use(requireAdmin(deps.config.adminToken));

    // Totals for the metrics dashboard (src/metrics.js). ?days=1..90, default 30.
    router.get("/metrics", async (req, res, next) => {
        try {
            res.json(await buildMetrics({ days: req.query.days, now: deps.now?.() ?? Date.now() }));
        } catch (error) {
            next(error);
        }
    });

    // Every signup, newest first.
    router.get("/beta-signups", async (req, res, next) => {
        try {
            const signups = await BetaSignup.find().sort({ createdAt: -1 });
            res.json({ signups: signups.map(signupJson) });
        } catch (error) {
            next(error);
        }
    });

    // Marks a signup invited (now) or not, keeping it on the list. { invited: true|false }.
    router.patch("/beta-signups/:id", async (req, res, next) => {
        try {
            if (typeof req.body?.invited !== "boolean") return res.status(400).json({ message: "Send { invited: true } or { invited: false }" });
            if (!mongoose.isValidObjectId(req.params.id)) return res.status(404).json({ message: "No such signup" });
            const change = req.body.invited ? { $set: { invitedAt: new Date(deps.now?.() ?? Date.now()) } } : { $unset: { invitedAt: 1 } };
            const signup = await BetaSignup.findByIdAndUpdate(req.params.id, change, { new: true });
            if (!signup) return res.status(404).json({ message: "No such signup" });
            res.json({ signup: signupJson(signup) });
        } catch (error) {
            next(error);
        }
    });

    // Clears one signup off the list. Signing up again puts the address back.
    router.delete("/beta-signups/:id", async (req, res, next) => {
        try {
            if (!mongoose.isValidObjectId(req.params.id)) return res.status(404).json({ message: "No such signup" });
            const { deletedCount } = await BetaSignup.deleteOne({ _id: req.params.id });
            if (deletedCount === 0) return res.status(404).json({ message: "No such signup" });
            res.status(204).end();
        } catch (error) {
            next(error);
        }
    });

    return router;
}

module.exports = { adminRoutes };
