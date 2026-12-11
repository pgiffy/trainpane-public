// Workouts pushed from the app. The athlete confirms the push in the app, so ingest queues
// the workout for upload; the upload worker is the only thing that writes to Strava.

const express = require("express");
const mongoose = require("mongoose");
const WorkoutJob = require("../models/WorkoutJob");
const { jobView } = require("../views");

const SPORT_TYPES = ["Run", "Ride", "VirtualRun", "VirtualRide", "Walk", "Workout"];
// The app sends at most 1200; this is the ceiling on TCX trackpoints.
const MAX_SAMPLES = 5000;
const WORKOUT_ID = /^[A-Za-z0-9-]{8,64}$/;

/// The reason a payload is refused, or null when it is usable.
function invalidReason(body) {
    if (!body || typeof body !== "object") return "Body must be a JSON object";
    if (typeof body.workout_id !== "string" || !WORKOUT_ID.test(body.workout_id)) return "workout_id must be the app's workout UUID";
    if (!body.name || typeof body.name !== "string") return "name is required";
    if (!SPORT_TYPES.includes(body.sport_type)) return `sport_type must be one of ${SPORT_TYPES.join(", ")}`;
    if (!body.start_date_local) return "start_date_local is required";
    if (!body.start_date_utc || Number.isNaN(Date.parse(body.start_date_utc))) return "start_date_utc must be a UTC timestamp";
    if (!(Number(body.elapsed_time) > 0)) return "elapsed_time must be a positive number of seconds";
    if (!Array.isArray(body.samples) || body.samples.length === 0) return "samples must be a non-empty array";
    return null;
}

function decimate(samples) {
    if (samples.length <= MAX_SAMPLES) return samples;
    const step = Math.ceil(samples.length / MAX_SAMPLES);
    return samples.filter((_, index) => index % step === 0);
}

function workoutRoutes() {
    const router = express.Router();

    /// Loads the signed-in user's job, or answers 404.
    async function ownJob(req, res) {
        if (!mongoose.isValidObjectId(req.params.id)) {
            res.status(404).json({ message: "Workout not found" });
            return null;
        }
        const job = await WorkoutJob.findOne({ _id: req.params.id, userId: req.user._id });
        if (!job) res.status(404).json({ message: "Workout not found" });
        return job;
    }

    /// Idempotent on workout_id: a retried push answers 200 with the job it already made.
    router.post("/", async (req, res, next) => {
        try {
            const reason = invalidReason(req.body);
            if (reason) return res.status(400).json({ message: reason });
            // Nothing would ever receive it: there is no approval step to wait in.
            if (!req.user.strava && !req.user.webhook) {
                return res.status(409).json({ message: "Connect Strava or set up a webhook before pushing" });
            }
            const body = req.body;

            const existing = await WorkoutJob.findOne({ userId: req.user._id, workoutId: body.workout_id });
            if (existing) return res.status(200).json({ job: jobView(existing), duplicate: true });

            const fields = {
                userId: req.user._id,
                workoutId: body.workout_id,
                source: String(body.source || ""),
                name: body.name,
                sport_type: body.sport_type,
                start_date_local: body.start_date_local,
                start_date_utc: body.start_date_utc,
                elapsed_time: Number(body.elapsed_time),
                moving_time: body.moving_time ? Number(body.moving_time) : undefined,
                distance: body.distance ? Number(body.distance) : undefined,
                trainer: body.trainer !== false,
                description: String(body.description || ""),
                summary: body.summary && typeof body.summary === "object" ? body.summary : {},
                samples: decimate(body.samples),
                // Not going to Strava when it isn't connected: the webhook only.
                status: req.user.strava ? "approved" : "skipped",
                ...(req.user.webhook && { webhookStatus: "pending", webhookNextAt: new Date(0) }),
            };
            try {
                const job = await WorkoutJob.create(fields);
                return res.status(201).json({ job: jobView(job), duplicate: false });
            } catch (error) {
                // Two copies of the same push racing each other.
                if (error.code !== 11000) throw error;
                const job = await WorkoutJob.findOne({ userId: req.user._id, workoutId: body.workout_id });
                return res.status(200).json({ job: jobView(job), duplicate: true });
            }
        } catch (error) {
            next(error);
        }
    });

    router.get("/", async (req, res, next) => {
        try {
            const filter = { userId: req.user._id };
            if (req.query.status) filter.status = String(req.query.status);
            const jobs = await WorkoutJob.aggregate([
                { $match: filter },
                { $addFields: { sampleCount: { $size: "$samples" } } },
                { $project: { samples: 0 } },
                { $sort: { createdAt: -1 } },
                { $limit: 100 },
            ]);
            res.json({ jobs: jobs.map(jobView) });
        } catch (error) {
            next(error);
        }
    });

    router.get("/:id", async (req, res, next) => {
        try {
            const job = await ownJob(req, res);
            if (job) res.json({ job: jobView(job) });
        } catch (error) {
            next(error);
        }
    });

    router.delete("/:id", async (req, res, next) => {
        try {
            const job = await ownJob(req, res);
            if (!job) return;
            if (job.status === "approved" || job.status === "processing" || job.webhookStatus === "pending") {
                return res.status(409).json({ message: "Workout is uploading; delete it once it finishes" });
            }
            await job.deleteOne();
            res.status(204).end();
        } catch (error) {
            next(error);
        }
    });

    return router;
}

module.exports = { workoutRoutes, invalidReason };
