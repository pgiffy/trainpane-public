const mongoose = require("mongoose");

// One workout's equipment report (`docs/hardware-and-usage-data.md`, part 1): what each
// device was, what the workout used it for, how well it held up and the athlete's word
// on it. No workout data. Kept apart from WorkoutJob so it outlives the upload, and
// deleted with the account.
const DeviceSchema = new mongoose.Schema(
    {
        name: { type: String, default: "" },
        manufacturer: { type: String },
        model: { type: String },
        firmware: { type: String },
        hardware: { type: String },
        software: { type: String },
        services: { type: [String], default: [] },
        roles: { type: [String], default: [] },
        secondsConnected: { type: Number, default: 0 },
        drops: { type: Number, default: 0 },
        longestGapSeconds: { type: Number, default: 0 },
        connectMs: { type: Number },
        connectFailures: { type: Number, default: 0 },
        controls: {
            type: new mongoose.Schema(
                { sent: Number, accepted: Number, refused: Number, firstResponseMs: Number },
                { _id: false }
            ),
        },
        // true worked, false didn't, absent when the athlete left it blank.
        worked: { type: Boolean },
        note: { type: String, default: "" },
    },
    { _id: false }
);

const DeviceReportSchema = new mongoose.Schema(
    {
        userId: { type: mongoose.Schema.Types.ObjectId, ref: "User", required: true, index: true },
        workoutId: { type: String, required: true },
        workoutKind: { type: String, required: true },
        workoutSeconds: { type: Number, default: 0 },
        appVersion: { type: String, default: "" },
        os: { type: String, default: "" },
        bluetoothAdapter: { type: String },
        devices: { type: [DeviceSchema], default: [] },
    },
    { timestamps: true }
);

DeviceReportSchema.index({ userId: 1, workoutId: 1 }, { unique: true });

module.exports = mongoose.models.DeviceReport || mongoose.model("DeviceReport", DeviceReportSchema);
