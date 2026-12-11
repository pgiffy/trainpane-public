// Garmin TCX v2 encoder for a WorkoutJob's sample series, so a workout reaches Strava
// through the file-upload endpoint with its heart rate, power and cadence streams.
// Copied from the personal site's backend/util/tcxEncoder.js. The app's Save TCX… uses
// the Rust port of the same encoder (core/src/tcx.rs); keep the two in step.
//
// Schema: http://www8.garmin.com/xmlschemas/TrainingCenterDatabasev2.xsd
// Strava's own extraction notes: https://developers.strava.com/docs/uploads/#TCX
//   - "runcadence as cadence" and "watts as power" are read from the Garmin TPX
//     extension, not the base schema.
//   - Activity type is detected from Sport="Running|Biking|Other" for file uploads that
//     don't also pass `sport_type` on the upload request — this caller always does, so
//     the Sport attribute only needs to be schema-valid, not maximally descriptive.

const XML_ESCAPES = { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&apos;" };
function esc(value) {
    return String(value).replace(/[&<>"']/g, (c) => XML_ESCAPES[c]);
}

function tcxSport(sportType) {
    if (sportType === "Run" || sportType === "VirtualRun") return "Running";
    if (sportType === "Ride" || sportType === "VirtualRide") return "Biking";
    return "Other";
}

function isoUtc(date) {
    return date.toISOString().replace(/\.\d{3}Z$/, "Z");
}

// Integrates cumulative distance from each sample's instantaneous speed, using the gap
// to the previous sample's `t` rather than assuming 1 Hz — ingestWorkout decimates long
// workouts by array index before storing them, which leaves uneven gaps near the tail.
function withCumulativeDistance(samples) {
    let distance = 0;
    let lastT = null;
    return samples.map((sample) => {
        if (lastT != null) distance += sample.speedMps * (sample.t - lastT);
        lastT = sample.t;
        return { ...sample, distanceMeters: distance };
    });
}

// Zero on a sample is the app's own convention for "no reading" (the core's averages
// filter the same way) — so those fields are omitted here rather than plotted as a false
// zero.
function trackpointXml(sample, startedAt, sport) {
    const time = isoUtc(new Date(startedAt.getTime() + sample.t * 1000));
    const lines = [`      <Trackpoint>`, `        <Time>${time}</Time>`];
    lines.push(`        <DistanceMeters>${sample.distanceMeters.toFixed(2)}</DistanceMeters>`);
    if (sample.heartRateBpm > 0) {
        lines.push(`        <HeartRateBpm><Value>${Math.round(sample.heartRateBpm)}</Value></HeartRateBpm>`);
    }
    // Native <Cadence> is bike crank RPM per the TCX schema; running cadence has to go
    // through the TPX extension's <RunCadence> instead, which is what Strava reads for it.
    if (sport === "Biking" && sample.cadenceRpm > 0) {
        lines.push(`        <Cadence>${Math.round(Math.min(sample.cadenceRpm, 254))}</Cadence>`);
    }
    const hasRunCadence = sport === "Running" && sample.cadenceRpm > 0;
    const hasWatts = sample.powerWatts > 0;
    if (hasRunCadence || hasWatts) {
        lines.push(`        <Extensions>`, `          <TPX xmlns="http://www.garmin.com/xmlschemas/ActivityExtension/v2">`);
        if (hasWatts) lines.push(`            <Watts>${Math.round(sample.powerWatts)}</Watts>`);
        if (hasRunCadence) lines.push(`            <RunCadence>${Math.round(sample.cadenceRpm)}</RunCadence>`);
        lines.push(`          </TPX>`, `        </Extensions>`);
    }
    lines.push(`      </Trackpoint>`);
    return lines.join("\n");
}

/// Builds a complete TCX document for one job. Throws rather than emitting a file with
/// nothing to plot — a job always has at least one sample and a start time by the time
/// it reaches approval, so a failure here means the ingest payload was malformed.
function buildTcx(job) {
    if (!Array.isArray(job.samples) || job.samples.length === 0) {
        throw new Error("Cannot build a TCX file with no samples");
    }
    if (!job.start_date_utc) {
        throw new Error("Job has no start_date_utc — cannot place trackpoints on the timeline");
    }
    const startedAt = new Date(job.start_date_utc);
    if (Number.isNaN(startedAt.getTime())) {
        throw new Error(`start_date_utc "${job.start_date_utc}" is not a valid date`);
    }

    const sport = tcxSport(job.sport_type);
    const samples = withCumulativeDistance(job.samples);
    const totalDistance = samples[samples.length - 1].distanceMeters;
    const totalSeconds = job.elapsed_time || samples[samples.length - 1].t;
    const trackpoints = samples.map((s) => trackpointXml(s, startedAt, sport)).join("\n");
    const startIso = isoUtc(startedAt);

    // Element order follows the schema exactly (Activity: Id then Lap; Lap:
    // TotalTimeSeconds, DistanceMeters, Calories, Intensity, TriggerMethod, Track) —
    // Calories is a required Lap element with no source data behind it here, so it's
    // sent as 0; Strava computes its own calorie estimate from HR/power/distance anyway.
    return [
        `<?xml version="1.0" encoding="UTF-8"?>`,
        `<TrainingCenterDatabase xmlns="http://www.garmin.com/xmlschemas/TrainingCenterDatabase/v2">`,
        `  <Activities>`,
        `    <Activity Sport="${sport}">`,
        `      <Id>${esc(startIso)}</Id>`,
        `      <Lap StartTime="${esc(startIso)}">`,
        `        <TotalTimeSeconds>${totalSeconds}</TotalTimeSeconds>`,
        `        <DistanceMeters>${totalDistance.toFixed(2)}</DistanceMeters>`,
        `        <Calories>0</Calories>`,
        `        <Intensity>Active</Intensity>`,
        `        <TriggerMethod>Manual</TriggerMethod>`,
        `        <Track>`,
        trackpoints,
        `        </Track>`,
        `      </Lap>`,
        `    </Activity>`,
        `  </Activities>`,
        `</TrainingCenterDatabase>`,
    ].join("\n");
}

module.exports = { buildTcx, tcxSport, isoUtc, withCumulativeDistance };
