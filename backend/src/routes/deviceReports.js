// Equipment reports from the app, sent when the athlete has turned sharing on. The core
// builds the body (`core/src/equipment.rs`); this keeps only the fields it knows, capped.

const express = require("express");
const DeviceReport = require("../models/DeviceReport");

const WORKOUT_ID = /^[A-Za-z0-9-]{8,64}$/;
const KINDS = ["run", "ride", "swim"];
const ROLES = ["power", "cadence", "speed", "incline", "distance", "heartRate", "footpod", "erg", "gearing", "controls"];
const SERVICES = ["FTMS", "Cycling Power", "Cycling Speed and Cadence", "Heart Rate", "Running Speed and Cadence", "Device Information", "Zwift controls"];
const MAX_DEVICES = 16;

const text = (value, max = 64) => (typeof value === "string" ? value.replace(/[\u0000-\u001f\u007f]/g, "").trim().slice(0, max) : undefined);
const count = (value) => (Number.isFinite(Number(value)) && Number(value) >= 0 ? Math.min(Number(value), 1e9) : 0);
const optionalCount = (value) => (value === null || value === undefined ? undefined : count(value));

function device(raw) {
    if (!raw || typeof raw !== "object") return null;
    const controls = raw.controls && typeof raw.controls === "object"
        ? {
            sent: count(raw.controls.sent),
            accepted: count(raw.controls.accepted),
            refused: count(raw.controls.refused),
            firstResponseMs: optionalCount(raw.controls.firstResponseMs),
        }
        : undefined;
    return {
        name: text(raw.name) || "",
        manufacturer: text(raw.manufacturer),
        model: text(raw.model),
        firmware: text(raw.firmware),
        hardware: text(raw.hardware),
        software: text(raw.software),
        services: Array.isArray(raw.services) ? [...new Set(raw.services.filter((s) => SERVICES.includes(s)))] : [],
        roles: Array.isArray(raw.roles) ? [...new Set(raw.roles.filter((r) => ROLES.includes(r)))] : [],
        secondsConnected: count(raw.secondsConnected),
        drops: count(raw.drops),
        longestGapSeconds: count(raw.longestGapSeconds),
        connectMs: optionalCount(raw.connectMs),
        connectFailures: count(raw.connectFailures),
        controls,
        worked: typeof raw.worked === "boolean" ? raw.worked : undefined,
        note: text(raw.note, 200) || "",
    };
}

function reportView(report) {
    return {
        workoutId: report.workoutId,
        workoutKind: report.workoutKind,
        workoutSeconds: report.workoutSeconds,
        appVersion: report.appVersion,
        os: report.os,
        bluetoothAdapter: report.bluetoothAdapter,
        devices: report.devices,
        createdAt: report.createdAt,
    };
}

function deviceReportRoutes() {
    const router = express.Router();

    /// Idempotent on workoutId: a resend answers 200 with the report already kept.
    router.post("/", async (req, res, next) => {
        try {
            const body = req.body || {};
            if (typeof body.workoutId !== "string" || !WORKOUT_ID.test(body.workoutId)) {
                return res.status(400).json({ message: "workoutId must be the app's workout UUID" });
            }
            if (!KINDS.includes(body.workoutKind)) return res.status(400).json({ message: `workoutKind must be one of ${KINDS.join(", ")}` });
            const devices = Array.isArray(body.devices) ? body.devices.slice(0, MAX_DEVICES).map(device).filter(Boolean) : [];
            if (devices.length === 0) return res.status(400).json({ message: "devices must be a non-empty array" });

            const existing = await DeviceReport.findOne({ userId: req.user._id, workoutId: body.workoutId });
            if (existing) return res.status(200).json({ report: reportView(existing), duplicate: true });
            const fields = {
                userId: req.user._id,
                workoutId: body.workoutId,
                workoutKind: body.workoutKind,
                workoutSeconds: count(body.workoutSeconds),
                appVersion: text(body.appVersion) || "",
                os: text(body.os) || "",
                bluetoothAdapter: text(body.bluetoothAdapter),
                devices,
            };
            try {
                const report = await DeviceReport.create(fields);
                return res.status(201).json({ report: reportView(report), duplicate: false });
            } catch (error) {
                if (error.code !== 11000) throw error;
                const report = await DeviceReport.findOne({ userId: req.user._id, workoutId: body.workoutId });
                return res.status(200).json({ report: reportView(report), duplicate: true });
            }
        } catch (error) {
            next(error);
        }
    });

    /// The athlete's own reports, newest first: what Help → Equipment reports… lists.
    router.get("/", async (req, res, next) => {
        try {
            const reports = await DeviceReport.find({ userId: req.user._id }).sort({ createdAt: -1 }).limit(100);
            res.json({ reports: reports.map(reportView) });
        } catch (error) {
            next(error);
        }
    });

    return router;
}

module.exports = { deviceReportRoutes };
