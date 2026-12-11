// Usage counts from the app, sent hourly when the athlete has opted in. No account: the
// batch carries a random install ID. Only the fields core/src/usage.rs produces are kept,
// each reduced to its expected shape, so nothing else can be stored through here.

const express = require("express");
const UsageBatch = require("../models/UsageBatch");

const INSTALL_ID = /^[A-Za-z0-9-]{8,64}$/;
const PANELS = ["landscape", "territory", "webPage", "whiteboard", "countdown", "stopwatch", "other"];
const KINDS = ["run", "ride", "swim"];
const OUTCOMES = ["pushed", "trashed", "unpushed"];
const PUSH_CODES = ["complete", "failed", "rejected", "unreachable", "other"];
const MAX_LIST = 200;

const code = (value, max = 40) => (typeof value === "string" ? value.replace(/[^A-Za-z0-9.\-_ :]/g, "").trim().slice(0, max) : "");
const count = (value) => (Number.isFinite(Number(value)) && Number(value) >= 0 ? Math.min(Number(value), 1e12) : 0);
const flag = (value) => value === true;
const list = (value, map) => (Array.isArray(value) ? value.slice(0, MAX_LIST).map(map).filter(Boolean) : []);

function counts(object, keyOk, limit = 60) {
    const out = {};
    if (!object || typeof object !== "object") return out;
    for (const [key, value] of Object.entries(object).slice(0, limit)) {
        if (keyOk(key)) out[key] = count(value);
    }
    return out;
}

function batch(body) {
    const onboarding = body.onboarding && typeof body.onboarding === "object" ? body.onboarding : {};
    const landscape = body.landscape && typeof body.landscape === "object" ? body.landscape : {};
    return {
        installId: body.installId,
        appVersion: code(body.appVersion),
        os: code(body.os),
        cpu: code(body.cpu, 16),
        launches: count(body.launches),
        panels: counts(body.panels, (key) => PANELS.includes(key)),
        workouts: list(body.workouts, (w) => (w && KINDS.includes(w.kind) && OUTCOMES.includes(w.outcome)
            ? { kind: w.kind, plan: flag(w.plan), erg: flag(w.erg), gearing: flag(w.gearing), overlay: flag(w.overlay), stepChime: flag(w.stepChime), minutes: count(w.minutes), outcome: w.outcome }
            : null)),
        pushes: list(body.pushes, (p) => (p && PUSH_CODES.includes(p.code)
            ? { ok: flag(p.ok), code: p.code, ...(p.seconds != null && { seconds: count(p.seconds) }) }
            : null)),
        updates: list(body.updates, (u) => (u ? { from: code(u.from), to: code(u.to), ok: flag(u.ok) } : null)),
        problems: counts(body.problems, (key) => /^[A-Za-z0-9.\-_:]{1,46}\.(warn|error)$/.test(key)),
        landscape: {
            minutes: count(landscape.minutes),
            frames: count(landscape.frames),
            framesOver20ms: count(landscape.framesOver20ms),
            framesOver33ms: count(landscape.framesOver33ms),
        },
        onboarding: {
            furthest: counts(onboarding.furthest, (key) => /^[A-Za-z0-9.\-_ ]{1,40}$/.test(key), 20),
            finished: count(onboarding.finished),
        },
    };
}

function usageRoutes() {
    const router = express.Router();
    router.use(express.json({ limit: "64kb" }));

    router.post("/", async (req, res, next) => {
        try {
            const body = req.body || {};
            if (typeof body.installId !== "string" || !INSTALL_ID.test(body.installId)) {
                return res.status(400).json({ message: "installId is required" });
            }
            await UsageBatch.create(batch(body));
            res.status(204).end();
        } catch (error) {
            next(error);
        }
    });

    return router;
}

module.exports = { usageRoutes };
