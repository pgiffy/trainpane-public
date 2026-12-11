//! Usage data (`docs/hardware-and-usage-data.md`, part 2), only when the athlete has opted
//! in. The list of what can be counted is fixed here, so neither app can send anything
//! outside it: launches, updates, minutes each extra panel is open, what each workout used
//! and how it ended, push outcomes, warning and error counts by log target (never the
//! message), Landscape frame times and how far the first-run setup got. No workout data,
//! no free text, no file names or URLs.
//!
//! The apps record into a [`UsageLog`], keep [`UsageLog::pending_json`] on disk between
//! launches, and send it hourly with a random install ID that isn't the account's.

use std::collections::BTreeMap;
use std::sync::Mutex;

use serde::{Deserialize, Serialize};

use crate::recording::WorkoutMode;

/// Extra panels whose open time is counted.
#[derive(Debug, Clone, Copy, PartialEq, Eq, uniffi::Enum)]
pub enum UsagePanel {
    Landscape,
    Territory,
    WebPage,
    Whiteboard,
    Countdown,
    Stopwatch,
    Other,
}

/// How a finished workout left the app.
#[derive(Debug, Clone, Copy, PartialEq, Eq, uniffi::Enum)]
pub enum UsageOutcome {
    Pushed,
    Trashed,
    /// Replaced by the next workout, or the app quit, before it was pushed or trashed.
    Unpushed,
}

/// What a workout used, tracked while it runs.
#[derive(Debug, Clone, Default, PartialEq)]
struct WorkoutUse {
    erg: bool,
    gearing: bool,
    overlay: bool,
}

#[derive(Debug, Clone, PartialEq)]
struct EndedWorkout {
    mode: WorkoutMode,
    plan: bool,
    step_chime: bool,
    seconds: f64,
    used: WorkoutUse,
}

/// What the batch says about the app and computer it came from.
#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct UsageContext {
    /// Random, made when the athlete opts in; not the account ID.
    pub install_id: String,
    pub app_version: String,
    pub os: String,
    /// `arm64` or `x86_64`.
    pub cpu: String,
}

const MAX_LIST: usize = 200;
const MAX_PROBLEM_KEYS: usize = 60;
const MAX_TEXT: usize = 40;

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct Counts {
    launches: u32,
    /// Seconds open, by panel name.
    panels: BTreeMap<String, f64>,
    workouts: Vec<WorkoutEntry>,
    pushes: Vec<PushEntry>,
    updates: Vec<UpdateEntry>,
    /// `target.level` → count.
    problems: BTreeMap<String, u32>,
    landscape: LandscapeEntry,
    onboarding: OnboardingEntry,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct WorkoutEntry {
    kind: String,
    plan: bool,
    erg: bool,
    gearing: bool,
    overlay: bool,
    step_chime: bool,
    minutes: u32,
    outcome: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct PushEntry {
    ok: bool,
    /// `complete`, `failed`, `rejected` (the API refused it) or `unreachable`.
    code: String,
    /// From the push to Strava's answer, when there was one.
    seconds: Option<u32>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct UpdateEntry {
    from: String,
    to: String,
    ok: bool,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct LandscapeEntry {
    minutes: u32,
    frames: u64,
    frames_over_20ms: u64,
    frames_over_33ms: u64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct OnboardingEntry {
    /// Furthest step reached, by name, and how often each was the furthest.
    furthest: BTreeMap<String, u32>,
    finished: u32,
}

#[derive(Debug, Default)]
struct State {
    counts: Counts,
    /// The running workout's use so far.
    using: WorkoutUse,
    overlay_on: bool,
    /// A finished workout waiting to learn how it left the app.
    ended: Option<EndedWorkout>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct Batch<'a> {
    install_id: &'a str,
    app_version: &'a str,
    os: &'a str,
    cpu: &'a str,
    #[serde(flatten)]
    counts: &'a Counts,
}

#[derive(Debug, Default, uniffi::Object)]
pub struct UsageLog {
    state: Mutex<State>,
}

#[uniffi::export]
impl UsageLog {
    #[uniffi::constructor]
    pub fn new() -> Self {
        Self::default()
    }

    pub fn launched(&self) {
        self.state.lock().unwrap().counts.launches += 1;
    }

    pub fn updated(&self, from: String, to: String, ok: bool) {
        let mut s = self.state.lock().unwrap();
        if s.counts.updates.len() < MAX_LIST {
            s.counts.updates.push(UpdateEntry { from: text(&from), to: text(&to), ok });
        }
    }

    pub fn panel_open(&self, panel: UsagePanel, seconds: f64) {
        if !(seconds > 0.0) {
            return;
        }
        let name = match panel {
            UsagePanel::Landscape => "landscape",
            UsagePanel::Territory => "territory",
            UsagePanel::WebPage => "webPage",
            UsagePanel::Whiteboard => "whiteboard",
            UsagePanel::Countdown => "countdown",
            UsagePanel::Stopwatch => "stopwatch",
            UsagePanel::Other => "other",
        };
        *self.state.lock().unwrap().counts.panels.entry(name.to_string()).or_default() += seconds.min(86_400.0);
    }

    /// A workout started: what it uses is counted from now. Tracked whether or not
    /// usage data is on, so turning it on mid-workout still describes the workout.
    pub fn workout_started(&self) {
        let mut s = self.state.lock().unwrap();
        let overlay = s.overlay_on;
        s.using = WorkoutUse { overlay, ..WorkoutUse::default() };
    }

    /// Overlay mode went on or off.
    pub fn overlay(&self, on: bool) {
        let mut s = self.state.lock().unwrap();
        s.overlay_on = on;
        s.using.overlay |= on;
    }

    /// The running workout wrote an ERG target.
    pub fn erg_written(&self) {
        self.state.lock().unwrap().using.erg = true;
    }

    /// The running workout sent a virtual gear's grade.
    pub fn gearing_written(&self) {
        self.state.lock().unwrap().using.gearing = true;
    }

    /// A workout ended with something to push. One still waiting for its outcome counts
    /// as unpushed.
    pub fn workout_ended(&self, mode: WorkoutMode, plan: bool, step_chime: bool, seconds: f64) {
        let mut s = self.state.lock().unwrap();
        if let Some(previous) = s.ended.take() {
            record_workout(&mut s.counts, previous, UsageOutcome::Unpushed);
        }
        let used = s.using.clone();
        s.ended = Some(EndedWorkout { mode, plan, step_chime, seconds, used });
    }

    /// How the last ended workout left the app; nothing when none is waiting.
    pub fn workout_outcome(&self, outcome: UsageOutcome) {
        let mut s = self.state.lock().unwrap();
        if let Some(workout) = s.ended.take() {
            record_workout(&mut s.counts, workout, outcome);
        }
    }

    pub fn push_result(&self, ok: bool, code: String, seconds: Option<f64>) {
        let mut s = self.state.lock().unwrap();
        if s.counts.pushes.len() < MAX_LIST {
            let code = match code.as_str() {
                "complete" | "failed" | "rejected" | "unreachable" => code,
                _ => "other".to_string(),
            };
            s.counts.pushes.push(PushEntry { ok, code, seconds: seconds.map(|v| v.max(0.0).round() as u32) });
        }
    }

    /// A warning or error was logged under `target` (a code-defined name such as `ble`).
    /// Only the count is kept, never the message.
    pub fn problem(&self, target: String, error: bool) {
        let key = format!("{}.{}", text(&target), if error { "error" } else { "warn" });
        let mut s = self.state.lock().unwrap();
        let problems = &mut s.counts.problems;
        if problems.len() < MAX_PROBLEM_KEYS || problems.contains_key(&key) {
            *problems.entry(key).or_default() += 1;
        }
    }

    /// One minute of the Landscape panel: frames drawn, and how many took over 20 and 33 ms.
    pub fn landscape_minute(&self, frames: u32, over_20ms: u32, over_33ms: u32) {
        let mut s = self.state.lock().unwrap();
        let l = &mut s.counts.landscape;
        l.minutes += 1;
        l.frames += u64::from(frames);
        l.frames_over_20ms += u64::from(over_20ms);
        l.frames_over_33ms += u64::from(over_33ms);
    }

    /// The first-run sheet closed (or the app quit) with `furthest` the last step reached.
    pub fn onboarding(&self, furthest: String, finished: bool) {
        let mut s = self.state.lock().unwrap();
        *s.counts.onboarding.furthest.entry(text(&furthest)).or_default() += 1;
        if finished {
            s.counts.onboarding.finished += 1;
        }
    }

    /// Everything not yet sent, or `None` when nothing has been counted. A workout still
    /// waiting for its outcome isn't in it yet.
    pub fn pending_json(&self, context: UsageContext) -> Option<String> {
        let s = self.state.lock().unwrap();
        if s.counts == Counts::default() {
            return None;
        }
        serde_json::to_string(&Batch {
            install_id: &text(&context.install_id),
            app_version: &text(&context.app_version),
            os: &text(&context.os),
            cpu: &text(&context.cpu),
            counts: &s.counts,
        })
        .ok()
    }

    /// Adds counts saved by an earlier launch (`pending_json`'s output). Anything else is
    /// ignored.
    pub fn merge_json(&self, json: String) {
        let Ok(saved) = serde_json::from_str::<Counts>(&json) else { return };
        let mut s = self.state.lock().unwrap();
        let c = &mut s.counts;
        c.launches += saved.launches;
        for (panel, seconds) in saved.panels {
            *c.panels.entry(panel).or_default() += seconds;
        }
        c.workouts.extend(saved.workouts);
        c.workouts.truncate(MAX_LIST);
        c.pushes.extend(saved.pushes);
        c.pushes.truncate(MAX_LIST);
        c.updates.extend(saved.updates);
        c.updates.truncate(MAX_LIST);
        for (key, count) in saved.problems {
            if c.problems.len() < MAX_PROBLEM_KEYS || c.problems.contains_key(&key) {
                *c.problems.entry(key).or_default() += count;
            }
        }
        c.landscape.minutes += saved.landscape.minutes;
        c.landscape.frames += saved.landscape.frames;
        c.landscape.frames_over_20ms += saved.landscape.frames_over_20ms;
        c.landscape.frames_over_33ms += saved.landscape.frames_over_33ms;
        for (step, count) in saved.onboarding.furthest {
            *c.onboarding.furthest.entry(step).or_default() += count;
        }
        c.onboarding.finished += saved.onboarding.finished;
    }

    /// Sent: start counting from zero. A workout waiting for its outcome stays.
    pub fn clear(&self) {
        self.state.lock().unwrap().counts = Counts::default();
    }
}

fn record_workout(counts: &mut Counts, w: EndedWorkout, outcome: UsageOutcome) {
    if counts.workouts.len() >= MAX_LIST {
        return;
    }
    counts.workouts.push(WorkoutEntry {
        kind: match w.mode {
            WorkoutMode::Running => "run",
            WorkoutMode::Biking => "ride",
            WorkoutMode::MockSwim => "swim",
        }
        .to_string(),
        plan: w.plan,
        erg: w.used.erg,
        gearing: w.used.gearing,
        overlay: w.used.overlay,
        step_chime: w.step_chime,
        minutes: (w.seconds.max(0.0) / 60.0).round() as u32,
        outcome: match outcome {
            UsageOutcome::Pushed => "pushed",
            UsageOutcome::Trashed => "trashed",
            UsageOutcome::Unpushed => "unpushed",
        }
        .to_string(),
    });
}

/// Short, printable, code-defined text only.
fn text(value: &str) -> String {
    value
        .chars()
        .filter(|c| c.is_ascii_alphanumeric() || matches!(c, '.' | '-' | '_' | ' ' | ':'))
        .take(MAX_TEXT)
        .collect::<String>()
        .trim()
        .to_string()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn context() -> UsageContext {
        UsageContext { install_id: "abc-123".into(), app_version: "0.4.0".into(), os: "macOS 15.3".into(), cpu: "arm64".into() }
    }

    fn ride(log: &UsageLog, seconds: f64) {
        log.workout_started();
        log.erg_written();
        log.workout_ended(WorkoutMode::Biking, true, true, seconds);
    }

    #[test]
    fn nothing_counted_means_nothing_to_send() {
        assert!(UsageLog::new().pending_json(context()).is_none());
    }

    #[test]
    fn counts_everything_into_one_batch() {
        let log = UsageLog::new();
        log.launched();
        log.updated("0.3.8".into(), "0.3.9".into(), true);
        log.panel_open(UsagePanel::Landscape, 60.0);
        log.panel_open(UsagePanel::Landscape, 30.0);
        ride(&log, 1800.0);
        log.workout_outcome(UsageOutcome::Pushed);
        ride(&log, 600.0);
        ride(&log, 900.0); // the 600 s one was never pushed or trashed
        log.push_result(true, "complete".into(), Some(12.4));
        log.push_result(false, "who knows".into(), None);
        log.problem("ble".into(), false);
        log.problem("ble".into(), false);
        log.problem("erg".into(), true);
        log.landscape_minute(3600, 2, 0);
        log.onboarding("account".into(), false);

        let batch: serde_json::Value = serde_json::from_str(&log.pending_json(context()).unwrap()).unwrap();
        assert_eq!(batch["installId"], "abc-123");
        assert_eq!(batch["cpu"], "arm64");
        assert_eq!(batch["launches"], 1);
        assert_eq!(batch["panels"]["landscape"], 90.0);
        assert_eq!(batch["workouts"].as_array().unwrap().len(), 2, "the 900 s one still waits for its outcome");
        assert_eq!(batch["workouts"][0]["outcome"], "pushed");
        assert_eq!(batch["workouts"][0]["minutes"], 30);
        assert_eq!(batch["workouts"][0]["erg"], true);
        assert_eq!(batch["workouts"][0]["gearing"], false);
        assert_eq!(batch["workouts"][1]["outcome"], "unpushed");
        assert_eq!(batch["pushes"][0]["seconds"], 12);
        assert_eq!(batch["pushes"][1]["code"], "other");
        assert_eq!(batch["problems"], serde_json::json!({"ble.warn": 2, "erg.error": 1}));
        assert_eq!(batch["landscape"]["framesOver20ms"], 2);
        assert_eq!(batch["onboarding"]["furthest"]["account"], 1);

        log.clear();
        log.workout_outcome(UsageOutcome::Trashed);
        let after: serde_json::Value = serde_json::from_str(&log.pending_json(context()).unwrap()).unwrap();
        assert_eq!(after["workouts"][0]["minutes"], 15, "the waiting workout survives a send");
        assert_eq!(after["launches"], 0);
    }

    #[test]
    fn a_workout_reports_what_it_used_while_it_ran() {
        let log = UsageLog::new();
        log.overlay(true);
        log.workout_started();
        log.overlay(false);
        log.gearing_written();
        log.workout_ended(WorkoutMode::Biking, false, false, 60.0);
        log.workout_outcome(UsageOutcome::Trashed);
        // The next workout starts clean, with overlay off now.
        log.workout_started();
        log.workout_ended(WorkoutMode::Running, false, false, 60.0);
        log.workout_outcome(UsageOutcome::Pushed);
        let batch: serde_json::Value = serde_json::from_str(&log.pending_json(context()).unwrap()).unwrap();
        let w = &batch["workouts"];
        assert_eq!((w[0]["overlay"].as_bool(), w[0]["gearing"].as_bool(), w[0]["erg"].as_bool()), (Some(true), Some(true), Some(false)));
        assert_eq!((w[1]["overlay"].as_bool(), w[1]["gearing"].as_bool(), w[1]["kind"].as_str()), (Some(false), Some(false), Some("run")));
    }

    #[test]
    fn saved_counts_merge_back() {
        let first = UsageLog::new();
        first.launched();
        first.problem("ble".into(), true);
        let saved = first.pending_json(context()).unwrap();

        let next = UsageLog::new();
        next.launched();
        next.merge_json(saved);
        next.merge_json("not json".into());
        let batch: serde_json::Value = serde_json::from_str(&next.pending_json(context()).unwrap()).unwrap();
        assert_eq!(batch["launches"], 2);
        assert_eq!(batch["problems"]["ble.error"], 1);
    }

    #[test]
    fn text_is_kept_to_codes() {
        let log = UsageLog::new();
        log.problem("ble\n<script>".into(), false);
        let batch: serde_json::Value = serde_json::from_str(&log.pending_json(context()).unwrap()).unwrap();
        assert_eq!(batch["problems"], serde_json::json!({"blescript.warn": 1}));
    }
}
