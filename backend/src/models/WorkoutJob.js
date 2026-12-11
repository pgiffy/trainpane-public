const mongoose = require("mongoose");

// A workout pushed from the app, from ingest to its Strava activity.
//
//   approved ─worker→ processing ─→ complete
//      ↑                  │
//      └─ rate limited ───┘        any step ─→ failed
//
// The athlete confirms the push in the app when the workout ends, so ingest creates the
// job approved. Ingest is idempotent on workout_id, so a workout cannot reach Strava twice.
// `skipped`: pushed without Strava connected, for the webhook only.
//
// The webhook delivery runs alongside, independently: webhookStatus pending → delivered,
// or failed after retries. None when the account had no webhook at push time.
const STATUSES = ["approved", "processing", "complete", "failed", "skipped"];
const WEBHOOK_STATUSES = ["pending", "delivered", "failed"];

const WorkoutJobSchema = new mongoose.Schema(
    {
        userId: { type: mongoose.Schema.Types.ObjectId, ref: "User", required: true, index: true },
        // The app's UUID for this workout: the idempotency key for ingest, and Strava's
        // external_id.
        workoutId: { type: String, required: true },
        source: { type: String, default: "" },
        name: { type: String, required: true },
        sport_type: { type: String, required: true },
        start_date_local: { type: String, required: true },
        start_date_utc: { type: String, required: true },
        elapsed_time: { type: Number, required: true },
        moving_time: { type: Number },
        distance: { type: Number },
        trainer: { type: Boolean, default: true },
        description: { type: String, default: "" },
        summary: { type: mongoose.Schema.Types.Mixed, default: {} },
        samples: { type: [mongoose.Schema.Types.Mixed], default: [] },
        status: { type: String, enum: STATUSES, default: "approved", index: true },
        // The worker leaves a job alone until then (Strava rate limits, retry backoff).
        nextAttemptAt: { type: Date, default: () => new Date(0) },
        attempts: { type: Number, default: 0 },
        stravaUploadId: { type: Number },
        // When the upload was handed to Strava, to give up on one stuck in processing.
        processingSince: { type: Date },
        stravaActivityId: { type: Number },
        error: { type: String, default: "" },
        uploadedAt: { type: Date },
        webhookStatus: { type: String, enum: WEBHOOK_STATUSES, index: true },
        webhookNextAt: { type: Date },
        webhookAttempts: { type: Number, default: 0 },
        webhookError: { type: String, default: "" },
        webhookDeliveredAt: { type: Date },
    },
    { timestamps: true }
);

WorkoutJobSchema.index({ userId: 1, workoutId: 1 }, { unique: true });

module.exports = mongoose.models.WorkoutJob || mongoose.model("WorkoutJob", WorkoutJobSchema);
module.exports.STATUSES = STATUSES;
