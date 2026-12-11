//! Workout recording and the ingest payload for the site queue
//! (`docs/architecture.md`, "Workout push to Strava"). The payload's JSON shape is the
//! ingest contract, so it is produced here, once, for every app.

use std::sync::Mutex;

use serde::Serialize;

use crate::plan::FtpTest;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, uniffi::Enum)]
pub enum WorkoutMode {
    Running,
    Biking,
    /// Dry-land swim work — pulling on an exercise band — with a heart-rate strap as the
    /// only sensor. Pushed as Strava's generic `Workout`, so it never pollutes real swim
    /// pace and distance, while its HR stream still gives intervals.icu an HR load.
    MockSwim,
}

/// What the app reads off its live state once a second. A metric is `None` while its
/// sensor is not reporting.
#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct SampleInput {
    pub elapsed_seconds: f64,
    pub engine_seconds: f64,
    pub distance_meters: f64,
    pub speed_mps: Option<f64>,
    pub power_watts: Option<f64>,
    pub heart_rate_bpm: Option<f64>,
    pub cadence_rpm: Option<f64>,
    pub incline_percent: Option<f64>,
    pub engine_running: bool,
}

/// One second of a workout. Field names match the ingest contract of the site backend.
#[derive(Debug, Clone, PartialEq, Serialize, uniffi::Record)]
#[serde(rename_all = "camelCase")]
pub struct WorkoutSample {
    pub t: i64,
    pub speed_mps: f64,
    pub power_watts: f64,
    pub heart_rate_bpm: f64,
    pub cadence_rpm: f64,
    pub incline_percent: f64,
    pub engine: bool,
}

/// Everything the review page needs to judge a workout before it reaches Strava.
#[derive(Debug, Clone, PartialEq, Serialize, uniffi::Record)]
#[serde(rename_all = "camelCase")]
pub struct WorkoutSummary {
    pub mode: String,
    pub elapsed_seconds: i64,
    pub engine_seconds: i64,
    pub distance_meters: f64,
    pub avg_speed_mps: f64,
    pub max_speed_mps: f64,
    pub avg_power_watts: f64,
    pub max_power_watts: f64,
    pub avg_heart_rate_bpm: f64,
    pub max_heart_rate_bpm: f64,
    pub avg_cadence_rpm: f64,
    pub avg_incline_percent: f64,
    pub sample_count: i64,
}

/// Ingest payload. `summary` and `samples` are carried for the approval page and are
/// what the site turns into a TCX file for Strava's upload endpoint — the only one that
/// accepts streams, which is why heart rate, power, and cadence need to reach it intact.
#[derive(Debug, Clone, PartialEq, Serialize, uniffi::Record)]
pub struct WorkoutPushPayload {
    /// A UUID the app generates when the workout starts. Lets ingest drop a retried push
    /// and becomes Strava's `external_id`.
    pub workout_id: String,
    pub source: String,
    pub name: String,
    pub sport_type: String,
    /// Local wall-clock time with no zone suffix, which is what Strava wants.
    pub start_date_local: String,
    /// Real UTC instant, alongside the naive local string above — the site needs an
    /// unambiguous instant to place TCX trackpoints on Strava's timeline.
    pub start_date_utc: String,
    pub elapsed_time: i64,
    pub moving_time: i64,
    pub distance: f64,
    pub trainer: bool,
    pub description: String,
    pub summary: WorkoutSummary,
    pub samples: Vec<WorkoutSample>,
}

/// What an FTP test came to: `ftp_watts` is `factor` of `best_watts`, the best average
/// power held over `window_seconds`.
#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct FtpEstimate {
    pub test: FtpTest,
    pub ftp_watts: i32,
    pub best_watts: f64,
    pub window_seconds: u32,
    pub factor: f64,
}

/// The JSON body for `POST /workout-push/ingest`.
#[uniffi::export]
pub fn workout_payload_json(payload: WorkoutPushPayload) -> String {
    serde_json::to_string(&payload).expect("a payload of plain fields always serializes")
}

/// `mm:ss`, or `h:mm:ss` from an hour up.
#[uniffi::export]
pub fn format_clock(seconds: i64) -> String {
    let (h, m, s) = (seconds / 3600, (seconds % 3600) / 60, seconds % 60);
    if h > 0 { format!("{h}:{m:02}:{s:02}") } else { format!("{m:02}:{s:02}") }
}

/// Keeps the payload inside the site's 500 kb body limit: a three-hour workout at this
/// many samples encodes to ~126 kb.
const MAX_SAMPLES: usize = 1_200;

#[derive(Debug, Default)]
struct State {
    samples: Vec<WorkoutSample>,
    ftp_test: Option<FtpTest>,
    /// The athlete's own note for the activity, the only description sent.
    note: String,
    elapsed_seconds: i64,
    engine_seconds: i64,
    distance_meters: f64,
}

/// Accumulates one sample per second while a workout runs, then renders the payload.
/// Only engine-running seconds contribute to the averages: a treadmill paused mid-run
/// would otherwise drag every average toward zero.
#[derive(Debug, uniffi::Object)]
pub struct WorkoutRecording {
    mode: WorkoutMode,
    /// Unix seconds.
    started_at: f64,
    /// The platform's UTC offset at `started_at`, for the local start time. Passed in
    /// because the core has no time-zone database of its own.
    utc_offset_seconds: i32,
    /// Generated by the app (the core has no randomness of its own, as it has no clock).
    workout_id: String,
    state: Mutex<State>,
}

#[uniffi::export]
impl WorkoutRecording {
    #[uniffi::constructor]
    pub fn new(mode: WorkoutMode, started_at: f64, utc_offset_seconds: i32, workout_id: String) -> Self {
        Self { mode, started_at, utc_offset_seconds, workout_id, state: Mutex::default() }
    }

    pub fn mode(&self) -> WorkoutMode {
        self.mode
    }

    pub fn append(&self, input: SampleInput) {
        let mut s = self.state.lock().unwrap();
        s.elapsed_seconds = input.elapsed_seconds.round() as i64;
        s.engine_seconds = input.engine_seconds.round() as i64;
        s.distance_meters = if self.mode == WorkoutMode::Running { input.distance_meters } else { 0.0 };
        let t = s.elapsed_seconds;
        s.samples.push(WorkoutSample {
            t,
            speed_mps: input.speed_mps.unwrap_or(0.0),
            power_watts: input.power_watts.unwrap_or(0.0),
            heart_rate_bpm: input.heart_rate_bpm.unwrap_or(0.0),
            cadence_rpm: input.cadence_rpm.unwrap_or(0.0),
            incline_percent: input.incline_percent.unwrap_or(0.0),
            engine: input.engine_running,
        });
    }

    pub fn is_empty(&self) -> bool {
        self.state.lock().unwrap().samples.is_empty()
    }

    /// Marks the workout as an FTP test (the plan's `ftpTest`), so it reports an estimate
    /// when it ends.
    pub fn set_ftp_test(&self, test: Option<FtpTest>) {
        self.state.lock().unwrap().ftp_test = test;
    }

    /// The note typed in the push popover, kept as typed. It becomes the activity's
    /// description, trimmed; with no note the activity has none.
    pub fn set_note(&self, note: String) {
        self.state.lock().unwrap().note = note;
    }

    /// The FTP the test came to, or `None` when this is not a test or the rider never held
    /// power for the test's whole window (a ramp abandoned inside its first minute, a
    /// 20-minute effort cut short).
    pub fn ftp_estimate(&self) -> Option<FtpEstimate> {
        let s = self.state.lock().unwrap();
        let test = s.ftp_test?;
        let window = test.window_seconds();
        let best = best_average_power(&s.samples, window)?;
        Some(FtpEstimate {
            test,
            ftp_watts: (best * test.factor()).round() as i32,
            best_watts: round2(best),
            window_seconds: window as u32,
            factor: test.factor(),
        })
    }

    pub fn payload(&self) -> WorkoutPushPayload {
        self.payload_with_limit(MAX_SAMPLES)
    }

    /// The whole workout as a TCX file, every sample kept (a file has no body limit).
    pub fn tcx(&self) -> String {
        crate::tcx::encode(&self.payload_with_limit(usize::MAX), self.started_at.floor() as i64)
    }
}

/// Two decimals, the precision the review page shows.
fn round2(value: f64) -> f64 {
    (value * 100.0).round() / 100.0
}

impl WorkoutRecording {
    fn payload_with_limit(&self, max_samples: usize) -> WorkoutPushPayload {
        let s = self.state.lock().unwrap();
        let working: Vec<&WorkoutSample> = s.samples.iter().filter(|sample| sample.engine).collect();
        let basis: Vec<&WorkoutSample> = if working.is_empty() { s.samples.iter().collect() } else { working };

        let mean = |value: fn(&WorkoutSample) -> f64| -> f64 {
            if basis.is_empty() { return 0.0; }
            round2(basis.iter().map(|sample| value(sample)).sum::<f64>() / basis.len() as f64)
        };
        let peak = |value: fn(&WorkoutSample) -> f64| -> f64 { basis.iter().map(|sample| value(sample)).fold(0.0, f64::max) };
        // Averages over the samples that actually carry the metric, so a strap that
        // joined late does not halve the average heart rate.
        let mean_of_present = |value: fn(&WorkoutSample) -> f64| -> f64 {
            let present: Vec<f64> = basis.iter().map(|sample| value(sample)).filter(|&v| v > 0.0).collect();
            if present.is_empty() { return 0.0; }
            round2(present.iter().sum::<f64>() / present.len() as f64)
        };

        let summary = WorkoutSummary {
            mode: match self.mode {
                WorkoutMode::Running => "running",
                WorkoutMode::Biking => "biking",
                WorkoutMode::MockSwim => "mock_swim",
            }
            .to_string(),
            elapsed_seconds: s.elapsed_seconds,
            engine_seconds: s.engine_seconds,
            distance_meters: (s.distance_meters * 10.0).round() / 10.0,
            avg_speed_mps: mean_of_present(|x| x.speed_mps),
            max_speed_mps: peak(|x| x.speed_mps),
            avg_power_watts: mean_of_present(|x| x.power_watts),
            max_power_watts: peak(|x| x.power_watts),
            avg_heart_rate_bpm: mean_of_present(|x| x.heart_rate_bpm),
            max_heart_rate_bpm: peak(|x| x.heart_rate_bpm),
            avg_cadence_rpm: mean_of_present(|x| x.cadence_rpm),
            avg_incline_percent: mean(|x| x.incline_percent),
            sample_count: s.samples.len() as i64,
        };

        let start = self.started_at.floor() as i64;
        let (sport_type, name) = match self.mode {
            WorkoutMode::Running => ("Run", "Treadmill run"),
            WorkoutMode::Biking => ("VirtualRide", "Indoor ride"),
            WorkoutMode::MockSwim => ("Workout", "Mock swim"),
        };
        WorkoutPushPayload {
            workout_id: self.workout_id.clone(),
            source: "trainpane".to_string(),
            name: name.to_string(),
            sport_type: sport_type.to_string(),
            start_date_local: civil_datetime(start + i64::from(self.utc_offset_seconds)),
            start_date_utc: format!("{}Z", civil_datetime(start)),
            // Push engine (working) time as the activity's elapsed duration: the paused
            // wall-clock seconds are not part of the workout the athlete wants recorded,
            // so the activity time on Strava reflects time actually spent working.
            elapsed_time: s.engine_seconds,
            moving_time: s.engine_seconds,
            distance: summary.distance_meters,
            trainer: true,
            description: s.note.trim().to_string(),
            samples: decimate(&s.samples, max_samples),
            summary,
        }
    }
}

/// The best mean power over any stretch of `window` seconds, by the samples' own clock
/// rather than their count, so a tick that came late never shortens the window. Every
/// second counts, paused ones included: easing off mid-effort is part of the effort.
/// `None` when the workout never spans the window or never had power.
fn best_average_power(samples: &[WorkoutSample], window: usize) -> Option<f64> {
    let span = window as i64 - 1;
    let mut best: Option<f64> = None;
    let mut first = 0;
    let mut sum = 0.0;
    for (last, sample) in samples.iter().enumerate() {
        sum += sample.power_watts;
        while sample.t - samples[first].t > span {
            sum -= samples[first].power_watts;
            first += 1;
        }
        // Full once it spans the window, or once a sample has fallen off its front: a
        // late tick can step the span from just under the window to just over it.
        if first > 0 || sample.t - samples[first].t >= span {
            let mean = sum / (last - first + 1) as f64;
            best = Some(best.map_or(mean, |b: f64| b.max(mean)));
        }
    }
    best.filter(|&watts| watts > 0.0)
}

/// Keeps the series spanning the whole workout instead of truncating it, and always
/// keeps the final sample so the end of the workout is represented. The stride leaves
/// room for that final sample, so the result never exceeds `limit`.
fn decimate(samples: &[WorkoutSample], limit: usize) -> Vec<WorkoutSample> {
    if limit <= 1 || samples.len() <= limit {
        return samples.to_vec();
    }
    let stride = samples.len().div_ceil(limit - 1);
    let mut kept: Vec<WorkoutSample> = samples.iter().step_by(stride).cloned().collect();
    if let Some(last) = samples.last() {
        if kept.last().map(|k| k.t) != Some(last.t) {
            kept.push(last.clone());
        }
    }
    kept
}

/// `YYYY-MM-DDTHH:MM:SS` for a count of seconds since 1970-01-01T00:00:00, using the
/// proleptic Gregorian calendar (Howard Hinnant's `civil_from_days`).
pub(crate) fn civil_datetime(seconds: i64) -> String {
    let days = seconds.div_euclid(86_400);
    let time = seconds.rem_euclid(86_400);
    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z.rem_euclid(146_097);
    let yoe = (doe - doe / 1_460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = doy - (153 * mp + 2) / 5 + 1;
    let month = if mp < 10 { mp + 3 } else { mp - 9 };
    let year = yoe + era * 400 + i64::from(month <= 2);
    format!("{year:04}-{month:02}-{day:02}T{:02}:{:02}:{:02}", time / 3600, time % 3600 / 60, time % 60)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn input(t: f64, power: Option<f64>, heart: Option<f64>, engine: bool) -> SampleInput {
        SampleInput {
            elapsed_seconds: t,
            engine_seconds: t,
            distance_meters: t * 3.0,
            speed_mps: None,
            power_watts: power,
            heart_rate_bpm: heart,
            cadence_rpm: None,
            incline_percent: Some(1.0),
            engine_running: engine,
        }
    }

    #[test]
    fn formats_dates_and_clocks() {
        assert_eq!(civil_datetime(0), "1970-01-01T00:00:00");
        assert_eq!(civil_datetime(1_700_000_000), "2023-11-14T22:13:20");
        assert_eq!(civil_datetime(951_782_400), "2000-02-29T00:00:00", "leap day");
        assert_eq!(civil_datetime(-1), "1969-12-31T23:59:59");
        assert_eq!(format_clock(65), "01:05");
        assert_eq!(format_clock(3_725), "1:02:05");
    }

    #[test]
    fn payload_uses_offset_for_local_and_utc_for_utc() {
        let recording = WorkoutRecording::new(WorkoutMode::Biking, 1_700_000_000.75, -5 * 3600, "w-1".into());
        recording.append(input(0.0, Some(200.0), None, true));
        let payload = recording.payload();
        assert_eq!(payload.start_date_utc, "2023-11-14T22:13:20Z");
        assert_eq!(payload.start_date_local, "2023-11-14T17:13:20");
        assert_eq!(payload.sport_type, "VirtualRide");
        assert_eq!(payload.distance, 0.0, "a ride carries no distance");
    }

    #[test]
    fn mock_swim_is_a_generic_workout_carrying_heart_rate() {
        let recording = WorkoutRecording::new(WorkoutMode::MockSwim, 0.0, 0, "w-1".into());
        recording.append(input(1.0, None, Some(130.0), true));
        recording.append(input(2.0, None, Some(150.0), true));
        let payload = recording.payload();
        assert_eq!(payload.sport_type, "Workout");
        assert_eq!(payload.name, "Mock swim");
        assert!(payload.trainer);
        assert_eq!(payload.distance, 0.0, "band work covers no distance");
        assert_eq!(payload.summary.mode, "mock_swim");
        assert_eq!(payload.summary.avg_heart_rate_bpm, 140.0);
        assert_eq!(payload.samples[1].heart_rate_bpm, 150.0);
    }

    #[test]
    fn averages_count_working_seconds_and_present_metrics_only() {
        let recording = WorkoutRecording::new(WorkoutMode::Running, 0.0, 0, "w-1".into());
        recording.append(input(1.0, Some(200.0), None, true));
        recording.append(input(2.0, Some(0.0), None, false)); // paused: left out
        recording.append(input(3.0, Some(300.0), Some(150.0), true)); // strap joins late
        let payload = recording.payload();
        let s = &payload.summary;
        assert_eq!(s.avg_power_watts, 250.0);
        assert_eq!(s.max_power_watts, 300.0);
        assert_eq!(s.avg_heart_rate_bpm, 150.0, "late strap does not halve the average");
        assert_eq!(s.avg_incline_percent, 1.0);
        assert_eq!(s.sample_count, 3);
        assert_eq!(payload.distance, 9.0);
        assert_eq!(payload.description, "", "nothing is written for the athlete");
    }

    #[test]
    fn the_note_is_the_whole_description() {
        let recording = WorkoutRecording::new(WorkoutMode::Biking, 0.0, 0, "w-1".into());
        recording.append(input(1.0, Some(200.0), None, true));
        recording.set_note("  Legs felt heavy.\n".into());
        assert_eq!(recording.payload().description, "Legs felt heavy.");
        recording.set_note("   ".into());
        assert_eq!(recording.payload().description, "");
    }

    #[test]
    fn decimation_spans_the_workout_and_keeps_the_end() {
        let recording = WorkoutRecording::new(WorkoutMode::Biking, 0.0, 0, "w-1".into());
        for t in 0..10_000 {
            recording.append(input(f64::from(t), Some(100.0), None, true));
        }
        let samples = recording.payload().samples;
        assert!(samples.len() <= MAX_SAMPLES, "{} samples", samples.len());
        assert_eq!(samples.first().unwrap().t, 0);
        assert_eq!(samples.last().unwrap().t, 9_999);
        assert_eq!(recording.payload_with_limit(20_000).samples.len(), 10_000, "short enough to send whole");
    }

    #[test]
    fn json_matches_the_ingest_contract() {
        let recording = WorkoutRecording::new(WorkoutMode::Running, 0.0, 0, "w-1".into());
        recording.append(input(1.0, None, Some(140.0), true));
        let json: serde_json::Value = serde_json::from_str(&workout_payload_json(recording.payload())).unwrap();
        for key in ["workout_id", "source", "name", "sport_type", "start_date_local", "start_date_utc", "elapsed_time", "moving_time", "distance", "trainer", "description"] {
            assert!(json.get(key).is_some(), "missing {key}");
        }
        assert_eq!(json["workout_id"], "w-1");
        assert_eq!(json["summary"]["avgHeartRateBpm"], 140.0);
        assert_eq!(json["summary"]["sampleCount"], 1);
        assert_eq!(json["samples"][0]["heartRateBpm"], 140.0);
        assert_eq!(json["samples"][0]["engine"], true);
    }

    fn ride(watts: impl Fn(i64) -> f64, seconds: i64) -> WorkoutRecording {
        let recording = WorkoutRecording::new(WorkoutMode::Biking, 0.0, 0, "w-ftp".into());
        for t in 0..seconds {
            recording.append(input(t as f64, Some(watts(t)), None, true));
        }
        recording
    }

    #[test]
    fn ramp_ftp_is_three_quarters_of_the_best_minute() {
        // A 20 W-a-minute ramp from 120 W, abandoned 30 s into the 320 W step.
        let recording = ride(|t| 120.0 + 20.0 * (t / 60) as f64, 630);
        assert_eq!(recording.ftp_estimate(), None, "no estimate until the workout is marked a test");
        recording.set_ftp_test(Some(FtpTest::Ramp));
        let estimate = recording.ftp_estimate().unwrap();
        // Best minute: the last 30 s at 300 W and 30 s at 320 W = 310 W.
        assert_eq!(estimate.best_watts, 310.0);
        assert_eq!(estimate.ftp_watts, 233, "75% of 310 W");
        assert_eq!(estimate.window_seconds, 60);
        assert_eq!(recording.payload().description, "", "the estimate stays in the app, not on the activity");
    }

    #[test]
    fn twenty_minute_ftp_is_95_percent_of_the_best_twenty_minutes() {
        // 10 minutes easy, then 20 at 260 W with one minute eased to 200 W.
        let recording = ride(|t| if t < 600 { 150.0 } else if (1_200..1_260).contains(&t) { 200.0 } else { 260.0 }, 1_800);
        recording.set_ftp_test(Some(FtpTest::TwentyMinute));
        let estimate = recording.ftp_estimate().unwrap();
        assert_eq!(estimate.best_watts, 257.0, "(19 × 260 + 200) / 20");
        assert_eq!(estimate.ftp_watts, 244);
    }

    #[test]
    fn ftp_needs_the_whole_window() {
        let short = ride(|_| 300.0, 1_199);
        short.set_ftp_test(Some(FtpTest::TwentyMinute));
        assert_eq!(short.ftp_estimate(), None, "a second short of 20 minutes is no 20-minute test");

        let no_power = ride(|_| 0.0, 120);
        no_power.set_ftp_test(Some(FtpTest::Ramp));
        assert_eq!(no_power.ftp_estimate(), None, "no power, no estimate");
    }

    #[test]
    fn ftp_window_follows_the_clock_not_the_sample_count() {
        // One sample every 2 s: 30 samples already span a minute.
        let recording = WorkoutRecording::new(WorkoutMode::Biking, 0.0, 0, "w-gaps".into());
        for step in 0..40 {
            recording.append(input(f64::from(step) * 2.0, Some(200.0), None, true));
        }
        recording.set_ftp_test(Some(FtpTest::Ramp));
        assert_eq!(recording.ftp_estimate().map(|e| e.best_watts), Some(200.0));
    }
}
