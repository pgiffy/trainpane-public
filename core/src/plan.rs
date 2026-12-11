//! Structured workouts: the JSON plan format (`docs/workout-plans.md`), Zwift's `.zwo`
//! files, the engine-time cursor, and the decision of what a plan writes to the trainer.

use std::sync::{Arc, Mutex};

use serde::Deserialize;

#[derive(Debug, Clone, Copy, PartialEq, Eq, uniffi::Enum)]
pub enum PlanSport {
    Bike,
    Run,
}

/// A plan that measures FTP. The estimate is worked out from the recording when the
/// workout ends (`WorkoutRecording::ftp_estimate`), from the best power the rider held over
/// the test's window, scaled by the test's factor.
#[derive(Debug, Clone, Copy, PartialEq, Eq, uniffi::Enum)]
pub enum FtpTest {
    /// One-minute steps that climb until the rider can't hold them: 75% of the best minute.
    Ramp,
    /// A 20-minute all-out effort: 95% of the best 20 minutes.
    TwentyMinute,
}

impl FtpTest {
    pub(crate) fn window_seconds(self) -> usize {
        match self {
            FtpTest::Ramp => 60,
            FtpTest::TwentyMinute => 1_200,
        }
    }

    pub(crate) fn factor(self) -> f64 {
        match self {
            FtpTest::Ramp => 0.75,
            FtpTest::TwentyMinute => 0.95,
        }
    }
}

#[derive(Debug, Clone, PartialEq, thiserror::Error, uniffi::Error)]
#[uniffi(flat_error)]
pub enum PlanError {
    #[error("{0}")]
    Invalid(String),
}

fn invalid<T>(message: impl Into<String>) -> Result<T, PlanError> {
    Err(PlanError::Invalid(message.into()))
}

/// A step with `repeat` blocks already flattened and both endpoints resolved into the
/// unit the engine drives: watts for a bike, metres per second for a run. A steady step
/// is a ramp with equal endpoints, so there is one interpolation path.
#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct PlanStep {
    pub name: Option<String>,
    /// Engine seconds. For a step measured by distance, the time it takes at its own pace:
    /// an estimate, for the profile chart and the time left overall.
    pub duration: f64,
    /// A run step measured by distance (`"miles"` or `"meters"`) rather than time: it ends
    /// once the workout has covered this many metres since it began.
    pub distance_meters: Option<f64>,
    /// The distance was written in `"meters"` (a track rep like 400 m), so the apps show it
    /// in metres rather than miles.
    pub in_meters: bool,
    /// A run step that lasts until the workout's distance reaches this mark (`"untilMiles"`),
    /// however far it had come when the step began: none at all if it is already past it.
    /// `distance_meters` and `duration` are then estimates from the steps before it, and the
    /// cursor's step carries the real length once the step has begun.
    pub until_meters: Option<f64>,
    pub start_value: f64,
    pub end_value: f64,
    /// Whether the app should hold this step with the FTMS control point. Always false
    /// for runs: treadmill speed is never driven.
    pub erg: bool,
    /// A bike step with no target, ridden by feel (an FTP test's 20-minute effort). Its
    /// values are 0 and it never holds ERG.
    pub open: bool,
    /// Engine seconds at which this step begins, counting a distance step by its estimated
    /// `duration`.
    pub cumulative_start: f64,
}

impl PlanStep {
    fn cumulative_end(&self) -> f64 {
        self.cumulative_start + self.duration
    }

    /// Linear in the driven unit, across the step's time or its distance. Pace ramps
    /// therefore interpolate speed, which is what makes a treadmill ramp look linear on the
    /// belt.
    fn value(&self, fraction: f64) -> f64 {
        self.start_value + (self.end_value - self.start_value) * fraction.clamp(0.0, 1.0)
    }

    /// The step as it runs when it begins `start_meters` into the workout: a step run until a
    /// mark is as long as what is left to it.
    fn from_start(&self, start_meters: f64) -> PlanStep {
        let mut step = self.clone();
        if let Some(until) = self.until_meters {
            let meters = (until - start_meters).max(0.0);
            step.distance_meters = Some(meters);
            step.duration = time_to_cover(meters, self.start_value, self.end_value);
        }
        step
    }
}

/// Where a step began, in both of the measures a step can end by.
#[derive(Debug, Clone, Copy, PartialEq)]
struct StepStart {
    seconds: f64,
    meters: f64,
}

/// Where the plan is at a given amount of engine time. Clamped to the last step once the
/// plan is over, with `finished` set, so callers never deal with an absent cursor.
#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct PlanCursor {
    pub step_index: u32,
    pub step_count: u32,
    pub step: PlanStep,
    pub elapsed_in_step: f64,
    pub remaining_in_step: f64,
    pub fraction_through_step: f64,
    pub target: f64,
    pub next_target: Option<f64>,
    /// Metres left in a step measured by distance; `None` for a timed step.
    pub remaining_meters: Option<f64>,
    /// Engine seconds left in the whole plan, distance steps counted at their own pace.
    pub remaining_in_plan: f64,
    pub fraction_through_plan: f64,
    pub finished: bool,
}

#[derive(Debug, uniffi::Object)]
pub struct WorkoutPlan {
    name: String,
    sport: PlanSport,
    ftp_test: Option<FtpTest>,
    /// The plan's `"hideClock"`: the apps keep the step's time and distance left out of sight
    /// until the plan is done, unless the athlete holds the pane's SHOW key.
    hide_clock: bool,
    /// Never empty: parsing rejects a plan without steps.
    steps: Vec<PlanStep>,
    /// Where each step reached so far began, then where the last one ended once the plan
    /// is over. A timed step ends at a time and a distance step at a distance, so with
    /// both in one plan the next step's start is only known once the workout gets there.
    starts: Mutex<Vec<StepStart>>,
}

#[uniffi::export]
impl WorkoutPlan {
    /// Parses and validates a plan file. `fallback_name` (the file name, say) labels a
    /// plan that has no `"name"`.
    #[uniffi::constructor]
    pub fn from_json(json: String, fallback_name: Option<String>) -> Result<Arc<Self>, PlanError> {
        match Self::parse(&json, fallback_name) {
            Ok(plan) => {
                log::info!(
                    "Loaded plan \"{}\": {:?}, {} steps, {:.0} s{}",
                    plan.name,
                    plan.sport,
                    plan.steps.len(),
                    plan.total_duration(),
                    if plan.uses_erg() { ", ERG" } else { "" }
                );
                Ok(Arc::new(plan))
            }
            Err(error) => {
                log::warn!("Rejected plan: {error}");
                Err(error)
            }
        }
    }

    /// Parses a Zwift workout file (`.zwo`, bike only). Its power is a fraction of FTP, so
    /// `ftp_watts` turns it into watts; a file that sets any power needs one.
    #[uniffi::constructor]
    pub fn from_zwo(xml: String, fallback_name: Option<String>, ftp_watts: Option<f64>) -> Result<Arc<Self>, PlanError> {
        match zwo::decode(&xml, ftp_watts).and_then(|raw| Self::from_raw(raw, fallback_name)) {
            Ok(plan) => {
                log::info!("Loaded .zwo plan \"{}\": {} steps, {:.0} s", plan.name, plan.steps.len(), plan.total_duration());
                Ok(Arc::new(plan))
            }
            Err(error) => {
                log::warn!("Rejected .zwo plan: {error}");
                Err(error)
            }
        }
    }

    pub fn name(&self) -> String {
        self.name.clone()
    }

    pub fn sport(&self) -> PlanSport {
        self.sport
    }

    pub fn ftp_test(&self) -> Option<FtpTest> {
        self.ftp_test
    }

    pub fn hide_clock(&self) -> bool {
        self.hide_clock
    }

    pub fn steps(&self) -> Vec<PlanStep> {
        self.steps.clone()
    }

    pub fn total_duration(&self) -> f64 {
        self.steps.last().map_or(0.0, PlanStep::cumulative_end)
    }

    pub fn uses_erg(&self) -> bool {
        self.steps.iter().any(|step| step.erg)
    }

    /// Starts the plan over from this moment in the workout, for a plan picked up partway
    /// through: its first step begins here, while a step run until a mark still counts the
    /// workout's own distance.
    pub fn begin(&self, engine_seconds: f64, distance_meters: f64) {
        *self.starts.lock().unwrap() = vec![StepStart { seconds: engine_seconds, meters: distance_meters }];
    }

    /// Where the plan is after `engine_seconds` of engine time and `distance_meters` of
    /// workout distance. Both only grow while the athlete is working, so the plan pane
    /// parks in lockstep with the Engine pane when they stop. A timed step ends by engine
    /// time, a distance step by distance; a bike plan can pass any distance.
    pub fn cursor(&self, engine_seconds: f64, distance_meters: f64) -> PlanCursor {
        let mut starts = self.starts.lock().unwrap();
        // Asked about an earlier moment (a new workout with this plan): forget the steps
        // that began after it.
        starts.retain(|start| start.seconds <= engine_seconds && start.meters <= distance_meters);
        if starts.is_empty() {
            starts.push(StepStart { seconds: 0.0, meters: 0.0 });
        }
        while starts.len() <= self.steps.len() {
            let start = *starts.last().unwrap();
            let step = self.steps[starts.len() - 1].from_start(start.meters);
            let end = match step.distance_meters {
                // Run until a mark the workout has already passed: skipped, taking no time.
                Some(meters) if meters <= 0.0 => start,
                Some(meters) if distance_meters >= start.meters + meters => {
                    StepStart { seconds: engine_seconds, meters: start.meters + meters }
                }
                None if engine_seconds >= start.seconds + step.duration => {
                    StepStart { seconds: start.seconds + step.duration, meters: distance_meters }
                }
                _ => break,
            };
            starts.push(end);
        }

        let count = self.steps.len() as u32;
        if starts.len() > self.steps.len() {
            let last = self.steps.last().expect("a validated plan always has at least one step");
            return PlanCursor {
                step_index: count - 1,
                step_count: count,
                step: last.clone(),
                elapsed_in_step: last.duration,
                remaining_in_step: 0.0,
                fraction_through_step: 1.0,
                target: last.end_value,
                next_target: None,
                remaining_meters: last.distance_meters.map(|_| 0.0),
                remaining_in_plan: 0.0,
                fraction_through_plan: 1.0,
                finished: true,
            };
        }
        let index = starts.len() - 1;
        let start = starts[index];
        let step = &self.steps[index].from_start(start.meters);
        let elapsed = (engine_seconds - start.seconds).max(0.0);
        let (fraction, remaining_meters) = match step.distance_meters {
            Some(meters) => {
                let covered = (distance_meters - start.meters).clamp(0.0, meters);
                (covered / meters, Some(meters - covered))
            }
            None if step.duration > 0.0 => ((elapsed / step.duration).min(1.0), None),
            None => (1.0, None),
        };
        let remaining_in_step = match step.distance_meters {
            Some(_) => step.duration * (1.0 - fraction),
            None => (step.duration - elapsed).max(0.0),
        };
        let remaining_in_plan = remaining_in_step + self.steps[index + 1..].iter().map(|s| s.duration).sum::<f64>();
        let total = self.total_duration();
        PlanCursor {
            step_index: index as u32,
            step_count: count,
            step: step.clone(),
            elapsed_in_step: elapsed,
            remaining_in_step,
            fraction_through_step: fraction,
            target: step.value(fraction),
            next_target: self.steps.get(index + 1).map(|next| next.start_value),
            remaining_meters,
            remaining_in_plan,
            fraction_through_plan: if total > 0.0 { (1.0 - remaining_in_plan / total).clamp(0.0, 1.0) } else { 1.0 },
            finished: false,
        }
    }
}

// MARK: - Decoding

/// The file as written. Ramps are a second endpoint on the same step (`toWatts` /
/// `toPace`) rather than a separate step kind, and `repeat` nests exactly one level.
#[derive(Deserialize, Default)]
#[serde(rename_all = "camelCase")]
struct RawStep {
    name: Option<String>,
    seconds: Option<f64>,
    miles: Option<f64>,
    meters: Option<f64>,
    until_miles: Option<f64>,
    watts: Option<f64>,
    to_watts: Option<f64>,
    pace: Option<String>,
    to_pace: Option<String>,
    erg: Option<bool>,
    repeat: Option<i64>,
    steps: Option<Vec<RawStep>>,
}

#[derive(Deserialize, Default)]
#[serde(rename_all = "camelCase")]
struct RawPlan {
    version: Option<i64>,
    name: Option<String>,
    sport: Option<String>,
    erg: Option<bool>,
    ftp_test: Option<String>,
    hide_clock: Option<bool>,
    steps: Option<Vec<RawStep>>,
}

const WATT_RANGE: std::ops::RangeInclusive<f64> = 0.0..=2000.0;
/// Seconds per mile. Anything outside this is a typo, not a workout.
const PACE_RANGE: std::ops::RangeInclusive<f64> = 180.0..=1800.0;
const METRES_PER_MILE: f64 = 1_609.344;
/// The longest distance step: 100 miles.
const MAX_STEP_METRES: f64 = 100.0 * METRES_PER_MILE;

impl WorkoutPlan {
    fn parse(json: &str, fallback_name: Option<String>) -> Result<Self, PlanError> {
        let raw: RawPlan = serde_json::from_str(json).or_else(|e| invalid(format!("Not a workout file: {e}")))?;
        Self::from_raw(raw, fallback_name)
    }

    /// Validates a decoded plan, from a JSON file or a translated `.zwo`.
    fn from_raw(raw: RawPlan, fallback_name: Option<String>) -> Result<Self, PlanError> {
        let sport = match raw.sport.as_deref() {
            Some("bike") => PlanSport::Bike,
            Some("run") => PlanSport::Run,
            _ => return invalid("\"sport\" must be \"bike\" or \"run\""),
        };
        if let Some(version) = raw.version.filter(|&v| v != 1) {
            return invalid(format!("Unsupported plan version {version}"));
        }
        let ftp_test = match (raw.ftp_test.as_deref(), sport) {
            (None, _) => None,
            (Some("ramp"), PlanSport::Bike) => Some(FtpTest::Ramp),
            (Some("twentyMinute"), PlanSport::Bike) => Some(FtpTest::TwentyMinute),
            (Some(_), PlanSport::Bike) => return invalid("\"ftpTest\" must be \"ramp\" or \"twentyMinute\""),
            (Some(_), PlanSport::Run) => return invalid("\"ftpTest\" is for bike plans"),
        };
        let raw_steps = match raw.steps {
            Some(steps) if !steps.is_empty() => steps,
            _ => return invalid("\"steps\" is empty"),
        };

        // Bike plans hold ERG by default; the file only needs `"erg"` to opt out, at
        // the plan level or per step (a free-ride block inside an otherwise-ERG plan).
        let erg_default = sport == PlanSport::Bike && raw.erg.unwrap_or(true);
        let mut builder = Builder { sport, erg_default, steps: Vec::new(), cumulative: 0.0, meters: 0.0, ordinal: 0 };

        for entry in &raw_steps {
            let Some(count) = entry.repeat else {
                builder.append(entry)?;
                continue;
            };
            if count <= 0 {
                return invalid(format!("Step {}: \"repeat\" must be greater than 0", builder.ordinal + 1));
            }
            let block = match &entry.steps {
                Some(block) if !block.is_empty() => block,
                _ => return invalid(format!("Step {}: a \"repeat\" block needs \"steps\"", builder.ordinal + 1)),
            };
            for _ in 0..count {
                for leaf in block {
                    builder.append(leaf)?;
                }
            }
        }

        let name = raw.name.or(fallback_name).unwrap_or_else(|| "Workout".to_string());
        let hide_clock = raw.hide_clock.unwrap_or(false);
        Ok(WorkoutPlan { name, sport, ftp_test, hide_clock, steps: builder.steps, starts: Mutex::new(Vec::new()) })
    }
}

struct Builder {
    sport: PlanSport,
    erg_default: bool,
    steps: Vec<PlanStep>,
    cumulative: f64,
    /// Metres the steps so far cover, a timed one at its pace: where a step run until a
    /// mark is estimated to begin.
    meters: f64,
    ordinal: usize,
}

impl Builder {
    fn append(&mut self, leaf: &RawStep) -> Result<(), PlanError> {
        self.ordinal += 1;
        let n = self.ordinal;
        if leaf.repeat.is_some() || leaf.steps.is_some() {
            return invalid(format!("Step {n}: \"repeat\" blocks cannot nest"));
        }
        // A run step is as long as a time or a distance, in miles or metres: exactly one.
        let distance = match (leaf.miles, leaf.meters) {
            (Some(_), Some(_)) => return invalid(format!("Step {n}: give \"miles\" or \"meters\", not both")),
            (Some(miles), None) => Some(("miles", miles, miles * METRES_PER_MILE)),
            (None, Some(meters)) => Some(("meters", meters, meters)),
            (None, None) => None,
        };
        // Or until the workout's distance reaches a mark, which takes the place of all three.
        let until_meters = match leaf.until_miles {
            None => None,
            Some(_) if leaf.seconds.is_some() || distance.is_some() => {
                return invalid(format!("Step {n}: give \"untilMiles\" or a length, not both"))
            }
            Some(_) if self.sport == PlanSport::Bike => {
                return invalid(format!("Step {n}: a bike step is measured in \"seconds\", not \"untilMiles\""))
            }
            Some(miles) if miles > 0.0 && miles * METRES_PER_MILE <= MAX_STEP_METRES => Some(miles * METRES_PER_MILE),
            Some(_) => return invalid(format!("Step {n}: \"untilMiles\" must be greater than 0 and at most 100")),
        };
        let distance_meters = match (leaf.seconds, distance) {
            (None, None) if until_meters.is_some() => until_meters.map(|until| (until - self.meters).max(0.0)),
            (Some(_), Some((unit, ..))) => return invalid(format!("Step {n}: give \"seconds\" or \"{unit}\", not both")),
            (None, Some((unit, ..))) if self.sport == PlanSport::Bike => {
                return invalid(format!("Step {n}: a bike step is measured in \"seconds\", not \"{unit}\""))
            }
            (None, Some((_, _, meters))) if meters > 0.0 && meters <= MAX_STEP_METRES => Some(meters),
            (None, Some(("miles", ..))) => return invalid(format!("Step {n}: \"miles\" must be greater than 0 and at most 100")),
            (None, Some(_)) => return invalid(format!("Step {n}: \"meters\" must be greater than 0 and at most 160934")),
            (Some(seconds), None) if seconds > 0.0 => None,
            _ => return invalid(format!("Step {n}: \"seconds\" must be greater than 0")),
        };
        let mut open = false;
        let (start, end) = match self.sport {
            PlanSport::Bike => {
                if leaf.pace.is_some() || leaf.to_pace.is_some() {
                    return invalid(format!("Step {n}: a bike step takes \"watts\", not \"pace\""));
                }
                match leaf.watts {
                    Some(watts) => (checked_watts(watts, n)?, checked_watts(leaf.to_watts.unwrap_or(watts), n)?),
                    // No target at all is a step ridden by feel, which only makes sense
                    // with ERG off: there is nothing for the trainer to hold.
                    None if leaf.erg == Some(false) && leaf.to_watts.is_none() => {
                        open = true;
                        (0.0, 0.0)
                    }
                    None => return invalid(format!("Step {n}: a bike step needs \"watts\" (or \"erg\": false to ride it by feel)")),
                }
            }
            PlanSport::Run => {
                if leaf.watts.is_some() || leaf.to_watts.is_some() {
                    return invalid(format!("Step {n}: a run step takes \"pace\", not \"watts\""));
                }
                let Some(pace) = &leaf.pace else {
                    return invalid(format!("Step {n}: a run step needs \"pace\""));
                };
                (speed_from_pace(pace, n)?, speed_from_pace(leaf.to_pace.as_ref().unwrap_or(pace), n)?)
            }
        };
        let seconds = match distance_meters {
            Some(meters) => time_to_cover(meters, start, end),
            None => leaf.seconds.unwrap_or_default(),
        };
        self.steps.push(PlanStep {
            name: leaf.name.clone(),
            duration: seconds,
            distance_meters,
            in_meters: leaf.meters.is_some(),
            until_meters,
            start_value: start,
            end_value: end,
            erg: self.sport == PlanSport::Bike && !open && leaf.erg.unwrap_or(self.erg_default),
            open,
            cumulative_start: self.cumulative,
        });
        self.cumulative += seconds;
        // A timed ramp is linear in speed over time, so it covers its mean speed.
        self.meters += distance_meters.unwrap_or(seconds * (start + end) / 2.0);
        Ok(())
    }
}

/// Seconds to cover `meters` while speed changes linearly with distance from `from` to
/// `to` m/s, as a distance ramp does: `∫ dx / v(x)`.
fn time_to_cover(meters: f64, from: f64, to: f64) -> f64 {
    if (to - from).abs() < 1e-9 {
        meters / from
    } else {
        meters * (to / from).ln() / (to - from)
    }
}

fn checked_watts(watts: f64, ordinal: usize) -> Result<f64, PlanError> {
    if !WATT_RANGE.contains(&watts) {
        return invalid(format!("Step {ordinal}: {} W is outside 0…2000 W", watts as i64));
    }
    Ok(watts)
}

/// `"m:ss"` per mile into metres per second, which is the unit the treadmill reports
/// and the unit a ramp has to interpolate in.
fn speed_from_pace(pace: &str, ordinal: usize) -> Result<f64, PlanError> {
    let parts: Vec<&str> = pace.split(':').collect();
    let parsed = match parts.as_slice() {
        [minutes, seconds] => minutes.parse::<u32>().ok().zip(seconds.parse::<u32>().ok()),
        _ => None,
    };
    let Some((minutes, seconds)) = parsed.filter(|&(_, seconds)| seconds < 60) else {
        return invalid(format!("Step {ordinal}: \"{pace}\" is not a pace like \"8:30\""));
    };
    let seconds_per_mile = f64::from(minutes) * 60.0 + f64::from(seconds);
    if !PACE_RANGE.contains(&seconds_per_mile) {
        return invalid(format!("Step {ordinal}: pace {pace} is outside 3:00…30:00 per mile"));
    }
    Ok(METRES_PER_MILE / seconds_per_mile)
}

// MARK: - Zwift files

/// Zwift's `.zwo` workouts, translated into the plan format so they're validated, cut into
/// steps and driven exactly like a JSON plan. Power in a `.zwo` is a fraction of FTP.
mod zwo {
    use super::{invalid, PlanError, RawPlan, RawStep};
    use quick_xml::events::{BytesStart, Event};
    use quick_xml::Reader;

    pub(super) fn decode(xml: &str, ftp_watts: Option<f64>) -> Result<RawPlan, PlanError> {
        let mut reader = Reader::from_str(xml);
        let mut plan = RawPlan { sport: Some("bike".into()), ..RawPlan::default() };
        let mut steps = Vec::new();
        let mut in_workout = false;
        let mut text_target: Option<&str> = None;
        loop {
            let event = reader.read_event().or_else(|e| invalid(format!("Not a Zwift workout file: {e}")))?;
            match event {
                Event::Start(tag) | Event::Empty(tag) if in_workout => {
                    let name = String::from_utf8_lossy(tag.local_name().as_ref()).into_owned();
                    // Captions shown during the ride; TrainPane has nowhere to put them.
                    if name.eq_ignore_ascii_case("textevent") || name.eq_ignore_ascii_case("textevents") {
                        continue;
                    }
                    let block = Block { tag: &tag, ordinal: steps.len() + 1, ftp: ftp_watts };
                    steps.push(block.step(&name)?);
                }
                Event::Start(tag) => match tag.local_name().as_ref() {
                    b"workout" => in_workout = true,
                    b"name" => text_target = Some("name"),
                    b"sportType" => text_target = Some("sportType"),
                    _ => {}
                },
                Event::Text(text) => {
                    let value = text.unescape().map(|t| t.trim().to_string()).unwrap_or_default();
                    match text_target.take() {
                        Some("name") if !value.is_empty() => plan.name = Some(value),
                        Some("sportType") if !value.eq_ignore_ascii_case("bike") => {
                            return invalid("Only bike .zwo files are supported");
                        }
                        _ => {}
                    }
                }
                Event::End(tag) => {
                    text_target = None;
                    if tag.local_name().as_ref() == b"workout" {
                        in_workout = false;
                    }
                }
                Event::Eof => break,
                _ => {}
            }
        }
        if steps.is_empty() {
            return invalid("The .zwo file has no workout steps");
        }
        plan.steps = Some(steps);
        Ok(plan)
    }

    /// One element of `<workout>`.
    struct Block<'a, 'b> {
        tag: &'a BytesStart<'b>,
        ordinal: usize,
        ftp: Option<f64>,
    }

    impl Block<'_, '_> {
        fn step(&self, name: &str) -> Result<RawStep, PlanError> {
            let n = self.ordinal;
            match name {
                "SteadyState" | "SolidState" => {
                    let power = match self.number("Power")? {
                        Some(power) => power,
                        None => self.required("PowerLow")?,
                    };
                    let watts = self.watts(power)?;
                    Ok(RawStep { seconds: Some(self.required("Duration")?), watts: Some(watts), ..RawStep::default() })
                }
                "Warmup" | "Cooldown" | "Ramp" => {
                    // PowerLow is where the ramp starts and PowerHigh where it ends, so a
                    // cool-down's PowerLow is the higher of the two.
                    let from = self.watts(self.required("PowerLow")?)?;
                    let to = self.watts(self.required("PowerHigh")?)?;
                    Ok(RawStep {
                        name: Some(match name { "Warmup" => "Warm-up", "Cooldown" => "Cool-down", _ => "Ramp" }.into()),
                        seconds: Some(self.required("Duration")?),
                        watts: Some(from),
                        to_watts: Some(to),
                        ..RawStep::default()
                    })
                }
                "IntervalsT" => {
                    let repeat = self.required("Repeat")?;
                    let on = self.number("OnPower")?.map_or_else(|| self.required("PowerOnLow"), Ok)?;
                    let off = self.number("OffPower")?.map_or_else(|| self.required("PowerOffLow"), Ok)?;
                    let on_step = RawStep { name: Some("On".into()), seconds: Some(self.required("OnDuration")?), watts: Some(self.watts(on)?), ..RawStep::default() };
                    let off_step = RawStep { name: Some("Off".into()), seconds: Some(self.required("OffDuration")?), watts: Some(self.watts(off)?), ..RawStep::default() };
                    if repeat.fract() != 0.0 {
                        return invalid(format!("Step {n}: Repeat must be a whole number"));
                    }
                    Ok(RawStep { repeat: Some(repeat as i64), steps: Some(vec![on_step, off_step]), ..RawStep::default() })
                }
                // Ridden by feel: no target, ERG off.
                "FreeRide" | "MaxEffort" => Ok(RawStep {
                    name: Some(if name == "FreeRide" { "Free ride".into() } else { "Max effort".into() }),
                    seconds: Some(self.required("Duration")?),
                    erg: Some(false),
                    ..RawStep::default()
                }),
                other => invalid(format!("Step {n}: <{other}> isn't supported in .zwo files")),
            }
        }

        fn number(&self, key: &str) -> Result<Option<f64>, PlanError> {
            let n = self.ordinal;
            for attribute in self.tag.attributes().flatten() {
                if attribute.key.local_name().as_ref().eq_ignore_ascii_case(key.as_bytes()) {
                    let text = String::from_utf8_lossy(&attribute.value).into_owned();
                    return match text.trim().parse::<f64>() {
                        Ok(value) => Ok(Some(value)),
                        Err(_) => invalid(format!("Step {n}: {key}=\"{text}\" is not a number")),
                    };
                }
            }
            Ok(None)
        }

        fn required(&self, key: &str) -> Result<f64, PlanError> {
            match self.number(key)? {
                Some(value) => Ok(value),
                None => invalid(format!("Step {}: needs {key}", self.ordinal)),
            }
        }

        /// A fraction of FTP into watts. Zwift writes 0.75 for 75%.
        fn watts(&self, fraction: f64) -> Result<f64, PlanError> {
            match self.ftp {
                Some(ftp) if ftp > 0.0 => Ok((fraction * ftp).round()),
                _ => invalid("Set your FTP in the Workout menu to ride a .zwo plan"),
            }
        }
    }
}

// MARK: - Built-in plans

/// Plans every app lists without a file: the FTP tests. Ordinary plan files, parsed and
/// validated like any other, so they can never drift from the format.
const BUILTIN_PLANS: [&str; 2] = [include_str!("../plans/ftp-ramp.json"), include_str!("../plans/ftp-20-minute.json")];

#[uniffi::export]
pub fn builtin_plans() -> Vec<Arc<WorkoutPlan>> {
    BUILTIN_PLANS
        .iter()
        .map(|json| Arc::new(WorkoutPlan::parse(json, None).expect("built-in plans are valid; the tests check")))
        .collect()
}

// MARK: - Ramp test end

/// How long power has to sit at 0 W before a ramp test counts as over, so a single
/// dropped-out reading does not end it.
const RAMP_GIVE_UP_SECONDS: f64 = 2.0;

#[derive(Debug, Default)]
struct RampWatchState {
    zero_since: Option<f64>,
    /// Said over and not ridden on since.
    told: bool,
}

/// Notices that a ramp test is over, so the app can show the result straight away
/// instead of waiting for Stop. Over means: past the first step (the warmup), power held
/// at 0 W for 2 seconds, or the last step run out. Says so once; a rider who gets going
/// again re-arms it, so giving up a second time says so again.
#[derive(Debug, Default, uniffi::Object)]
pub struct RampTestWatch {
    state: Mutex<RampWatchState>,
}

#[uniffi::export]
impl RampTestWatch {
    #[uniffi::constructor]
    pub fn new() -> Self {
        Self::default()
    }

    /// One workout tick. `power_watts` is the raw reading, `None` with no power meter: a
    /// meter that drops out is not the rider giving up. `now` is any monotonic clock in
    /// seconds. True when the test has just come to an end.
    pub fn update(&self, now: f64, cursor: PlanCursor, power_watts: Option<f64>) -> bool {
        let mut s = self.state.lock().unwrap();
        if cursor.finished {
            let over = !s.told;
            s.told = true;
            return over;
        }
        match power_watts {
            Some(watts) if watts > 0.0 => {
                s.zero_since = None;
                s.told = false;
                false
            }
            Some(_) if cursor.step_index > 0 => {
                let since = *s.zero_since.get_or_insert(now);
                if s.told || now - since < RAMP_GIVE_UP_SECONDS {
                    return false;
                }
                s.told = true;
                true
            }
            _ => {
                s.zero_since = None;
                false
            }
        }
    }
}

// MARK: - ERG driving

#[derive(Debug, Clone, PartialEq, Eq, uniffi::Enum)]
pub enum ErgAction {
    NoChange,
    SetTarget { watts: i32 },
    /// Send one FTMS Stop and report this reason.
    Release { reason: String },
}

/// Ramps change target continuously; at the 2 Hz tick that is 1200 control-point writes
/// over a ten-minute ramp. Quantize the value and rate-limit the writes.
const ERG_QUANTUM: f64 = 5.0;
const ERG_INTERVAL: f64 = 5.0;

#[derive(Debug, Default)]
struct DriverState {
    watts: Option<i32>,
    wrote: Option<f64>,
    step: Option<u32>,
    /// The offset in force at the last write, so a change to it writes at once.
    offset: i32,
}

/// The most the rider's offset can move a plan's targets, either way.
const MAX_OFFSET: i32 = 200;

/// Decides what a plan should write to the trainer. Free of any Bluetooth API: it returns
/// "set this target", "release" or nothing, and the app performs it. That keeps the
/// quantization, the rate limit and the release rules testable without hardware.
#[derive(Debug, Default, uniffi::Object)]
pub struct PlanErgDriver {
    state: Mutex<DriverState>,
    /// The rider's own adjustment to every target, in watts (the panel's −/+), for the rest
    /// of the workout. Kept apart from `state`, which a free-ride step clears.
    offset: Mutex<i32>,
}

#[uniffi::export]
impl PlanErgDriver {
    #[uniffi::constructor]
    pub fn new() -> Self {
        Self::default()
    }

    /// True while the plan is holding the trainer, i.e. a Stop is owed.
    pub fn is_holding(&self) -> bool {
        self.state.lock().unwrap().watts.is_some()
    }

    /// Moves every target by `delta` watts from now on (5 W a tap in the apps), within
    /// ±200 W. Returns the new offset. The next `action` writes it straight away.
    pub fn adjust_offset(&self, delta: i32) -> i32 {
        let mut offset = self.offset.lock().unwrap();
        *offset = (*offset + delta).clamp(-MAX_OFFSET, MAX_OFFSET);
        log::info!("ERG offset {:+} W", *offset);
        *offset
    }

    pub fn offset(&self) -> i32 {
        *self.offset.lock().unwrap()
    }

    /// Back to the plan's own targets: a new workout starts with none.
    pub fn reset_offset(&self) {
        *self.offset.lock().unwrap() = 0;
    }

    /// `manual_override` wins over the step's own `erg` flag either way: `false` pauses
    /// mid-step (even one the plan wants held), `true` forces a hold through a free-ride
    /// step, `None` follows the step exactly as the file wrote it. `now` is any monotonic
    /// clock in seconds.
    pub fn action(
        &self,
        cursor: PlanCursor,
        sport: PlanSport,
        engine_running: bool,
        manual_override: Option<bool>,
        now: f64,
    ) -> ErgAction {
        // Runs are display only: FTMS can set a treadmill speed, but nothing in this app
        // implements or tests that, and a belt is not something to drive untested.
        if sport != PlanSport::Bike {
            return ErgAction::NoChange;
        }
        // Plan over: let the trainer go regardless of any manual override.
        if cursor.finished {
            return self.release("Plan complete — ERG released".to_string());
        }
        if !manual_override.unwrap_or(cursor.step.erg) {
            let reason = if manual_override == Some(false) { "ERG paused — tap to resume" } else { "Free ride — ERG released" };
            return self.release(reason.to_string());
        }
        let mut s = self.state.lock().unwrap();
        // Engine held: the athlete has stopped, the plan is not advancing, and the trainer
        // keeps whatever it was last told. Not yet holding is different — nothing has been
        // told, so the current target goes out now rather than leaving the trainer (and the
        // widget) on a stale value until the first pedal stroke.
        if !engine_running && s.watts.is_some() {
            return ErgAction::NoChange;
        }

        let offset = self.offset();
        let planned = ((cursor.target / ERG_QUANTUM).round() * ERG_QUANTUM) as i32;
        let target = (planned + offset).max(0);
        // A step boundary or a new offset writes immediately; inside a step the rate limit
        // applies, so a ramp moves in 5 W steps at most once every 5 s.
        if let (Some(step), Some(last), Some(wrote)) = (s.step, s.watts, s.wrote) {
            if step == cursor.step_index && offset == s.offset && (target == last || now - wrote < ERG_INTERVAL) {
                return ErgAction::NoChange;
            }
        }
        if s.step != Some(cursor.step_index) {
            log::info!("Plan step {}/{}: ERG target {target} W", cursor.step_index + 1, cursor.step_count);
        }
        *s = DriverState { watts: Some(target), wrote: Some(now), step: Some(cursor.step_index), offset };
        ErgAction::SetTarget { watts: target }
    }

    /// Releases the trainer if the plan is holding it. Idempotent: a second call is
    /// `NoChange`.
    pub fn release(&self, reason: String) -> ErgAction {
        let mut s = self.state.lock().unwrap();
        if s.watts.is_none() {
            return ErgAction::NoChange;
        }
        *s = DriverState::default();
        log::info!("{reason}");
        ErgAction::Release { reason }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const BIKE_JSON: &str = r#"
    {
      "version": 1,
      "name": "Sweet spot 3x12",
      "sport": "bike",
      "steps": [
        { "name": "Warmup", "seconds": 600, "watts": 140, "toWatts": 200 },
        { "repeat": 3, "steps": [
          { "name": "SS", "seconds": 720, "watts": 245 },
          { "name": "Recover", "seconds": 300, "watts": 130, "erg": false }
        ]},
        { "name": "Cooldown", "seconds": 300, "watts": 120 }
      ]
    }"#;

    impl WorkoutPlan {
        /// A timed plan's cursor: distance doesn't move it.
        fn at(&self, engine_seconds: f64) -> PlanCursor {
            self.cursor(engine_seconds, 0.0)
        }
    }

    fn decode(json: &str) -> WorkoutPlan {
        WorkoutPlan::parse(json, None).unwrap_or_else(|e| panic!("unexpected rejection: {e}"))
    }

    #[test]
    fn parses_bike_plan_and_flattens_repeats() {
        let plan = decode(BIKE_JSON);
        assert_eq!(plan.name, "Sweet spot 3x12");
        assert_eq!(plan.sport, PlanSport::Bike);
        assert_eq!(plan.steps.len(), 8, "3 repeats of 2 steps plus warmup and cooldown");
        assert_eq!(plan.total_duration(), 600.0 + 3.0 * 1020.0 + 300.0);
        assert_eq!(plan.steps[1].cumulative_start, 600.0);
        assert_eq!(plan.steps[7].cumulative_start, 3660.0);
        let names: Vec<_> = plan.steps.iter().map(|s| s.name.clone().unwrap()).collect();
        assert_eq!(names, ["Warmup", "SS", "Recover", "SS", "Recover", "SS", "Recover", "Cooldown"]);
    }

    #[test]
    fn cursor_walks_steps_in_engine_time() {
        let plan = decode(BIKE_JSON);

        let start = plan.at(0.0);
        assert_eq!(start.step_index, 0);
        assert_eq!(start.target, 140.0, "t=0 target is the ramp start");
        assert_eq!(start.remaining_in_step, 600.0);
        assert_eq!(start.next_target, Some(245.0), "next target is the interval");
        assert!(!start.finished);

        // Exact boundary belongs to the step that is starting, not the one that ended.
        let boundary = plan.at(600.0);
        assert_eq!(boundary.step_index, 1);
        assert_eq!(boundary.elapsed_in_step, 0.0);
        assert_eq!(boundary.target, 245.0);

        let last_recovery = plan.at(3659.0);
        assert_eq!(last_recovery.step_index, 6, "t=3659 is the third recovery");
        assert_eq!(last_recovery.next_target, Some(120.0), "next is the cooldown");

        let cooldown = plan.at(3700.0);
        assert_eq!(cooldown.step_index, 7);
        assert_eq!(cooldown.next_target, None, "the last step has no next target");
        assert!((cooldown.fraction_through_step - 40.0 / 300.0).abs() < 1e-9);
    }

    #[test]
    fn ramp_interpolates_between_endpoints() {
        let plan = decode(BIKE_JSON);
        assert_eq!(plan.at(300.0).target, 170.0, "ramp midpoint");
        assert_eq!(plan.at(150.0).target, 155.0, "ramp quarter point");
        // A steady step holds its value all the way through.
        assert_eq!(plan.at(700.0).target, 245.0);
        assert_eq!(plan.at(1300.0).target, 245.0);
    }

    #[test]
    fn finished_plan_clamps_to_last_step() {
        let plan = decode(BIKE_JSON);
        let end = plan.at(plan.total_duration());
        assert!(end.finished, "finished at exactly the total duration");
        assert_eq!(end.step_index as usize, plan.steps.len() - 1);
        assert_eq!(end.remaining_in_step, 0.0);
        assert_eq!(end.target, 120.0, "a finished cursor reports the final target");
        assert!(plan.at(99_999.0).finished);
        assert!(!plan.at(plan.total_duration() - 0.5).finished, "not finished half a second early");
    }

    #[test]
    fn erg_defaults_and_overrides() {
        let plan = decode(BIKE_JSON);
        assert!(plan.uses_erg());
        assert!(plan.steps[1].erg, "erg defaults on for a bike plan with no \"erg\" key anywhere");
        assert!(!plan.steps[2].erg, "the recovery overrides to erg: false");

        let opt_out = decode(r#"{ "sport": "bike", "erg": false, "steps": [ { "seconds": 60, "watts": 200 } ] }"#);
        assert!(!opt_out.uses_erg(), "a top-level \"erg\": false opts out");
        assert_eq!(opt_out.name, "Workout", "an unnamed plan falls back");
    }

    #[test]
    fn builtin_ftp_tests_load() {
        let plans = builtin_plans();
        let names: Vec<_> = plans.iter().map(|plan| plan.name()).collect();
        assert_eq!(names, ["FTP ramp test", "FTP 20-minute test"]);

        let ramp = &plans[0];
        assert_eq!(ramp.ftp_test(), Some(FtpTest::Ramp));
        assert_eq!(ramp.steps.len(), 26, "a warmup and 25 one-minute steps");
        assert_eq!((ramp.steps[1].start_value, ramp.steps[25].start_value), (120.0, 600.0), "120 W up to 600 W in 20 W steps");
        assert!(ramp.steps.iter().all(|step| step.erg && !step.open), "the ramp holds every step");

        let twenty = &plans[1];
        assert_eq!(twenty.ftp_test(), Some(FtpTest::TwentyMinute));
        let effort = twenty.steps.iter().find(|step| step.name.as_deref() == Some("20 min all out")).unwrap();
        assert!(effort.open && !effort.erg, "the effort is ridden by feel");
        assert_eq!(effort.duration, 1_200.0);
    }

    #[test]
    fn a_ramp_test_is_over_after_two_seconds_at_zero() {
        let ramp = &builtin_plans()[0];
        let watch = RampTestWatch::new();
        // Coasting in the warmup is not giving up.
        assert!(!watch.update(10.0, ramp.at(10.0), Some(0.0)));
        assert!(!watch.update(13.0, ramp.at(13.0), Some(0.0)));
        // Into the ramp: a dropped meter is not giving up, one zero reading is not enough.
        let ramp_on = ramp.at(400.0);
        assert!(!watch.update(400.0, ramp_on.clone(), None));
        assert!(!watch.update(401.0, ramp_on.clone(), Some(0.0)));
        assert!(!watch.update(402.0, ramp_on.clone(), Some(250.0)), "back on the pedals");
        assert!(!watch.update(403.0, ramp_on.clone(), Some(0.0)));
        assert!(!watch.update(404.5, ramp_on.clone(), Some(0.0)));
        assert!(watch.update(405.0, ramp_on.clone(), Some(0.0)), "2 s at 0 W");
        assert!(!watch.update(406.0, ramp_on.clone(), Some(0.0)), "said once");
        // Riding on re-arms it.
        assert!(!watch.update(407.0, ramp_on.clone(), Some(300.0)));
        assert!(!watch.update(408.0, ramp_on.clone(), Some(0.0)));
        assert!(watch.update(410.0, ramp_on, Some(0.0)));
    }

    #[test]
    fn a_ramp_test_is_over_when_the_ramp_runs_out() {
        let ramp = &builtin_plans()[0];
        let watch = RampTestWatch::new();
        let end = ramp.at(10_000.0);
        assert!(end.finished);
        assert!(watch.update(0.0, end.clone(), Some(600.0)));
        assert!(!watch.update(1.0, end, Some(600.0)), "said once");
    }

    #[test]
    fn open_steps_need_erg_off() {
        let plan = decode(r#"{ "sport": "bike", "steps": [ { "seconds": 60, "watts": 100 }, { "seconds": 60, "erg": false } ] }"#);
        assert!(plan.steps[1].open && !plan.steps[1].erg);
        assert_eq!(plan.at(70.0).target, 0.0, "an open step has no target");
        assert!(!plan.steps[0].open);

        for json in [
            r#"{ "sport": "bike", "steps": [ { "seconds": 60 } ] }"#,
            r#"{ "sport": "bike", "steps": [ { "seconds": 60, "erg": true } ] }"#,
            r#"{ "sport": "bike", "steps": [ { "seconds": 60, "erg": false, "toWatts": 200 } ] }"#,
        ] {
            assert!(WorkoutPlan::parse(json, None).is_err(), "{json} should be rejected");
        }
    }

    #[test]
    fn ftp_test_field_is_checked() {
        assert_eq!(decode(r#"{ "sport": "bike", "steps": [ { "seconds": 60, "watts": 100 } ] }"#).ftp_test(), None);
        for json in [
            r#"{ "sport": "bike", "ftpTest": "sprint", "steps": [ { "seconds": 60, "watts": 100 } ] }"#,
            r#"{ "sport": "run", "ftpTest": "ramp", "steps": [ { "seconds": 60, "pace": "8:00" } ] }"#,
        ] {
            assert!(WorkoutPlan::parse(json, None).is_err(), "{json} should be rejected");
        }
    }

    #[test]
    fn hide_clock_is_off_unless_asked_for() {
        assert!(!decode(r#"{ "sport": "bike", "steps": [ { "seconds": 60, "watts": 100 } ] }"#).hide_clock());
        assert!(decode(r#"{ "sport": "run", "hideClock": true, "steps": [ { "miles": 1, "pace": "8:00" } ] }"#).hide_clock());
        assert!(!decode(r#"{ "sport": "bike", "hideClock": false, "steps": [ { "seconds": 60, "watts": 100 } ] }"#).hide_clock());
        let json = r#"{ "sport": "bike", "hideClock": "yes", "steps": [ { "seconds": 60, "watts": 100 } ] }"#;
        assert!(WorkoutPlan::parse(json, None).is_err());
    }

    #[test]
    fn unnamed_plan_takes_the_fallback_name() {
        let json = r#"{ "sport": "bike", "steps": [ { "seconds": 60, "watts": 200 } ] }"#;
        assert_eq!(WorkoutPlan::parse(json, Some("tempo".into())).unwrap().name, "tempo");
        assert_eq!(WorkoutPlan::parse(BIKE_JSON, Some("file".into())).unwrap().name, "Sweet spot 3x12");
    }

    #[test]
    fn run_pace_becomes_speed_and_ramps_in_speed() {
        let plan = decode(
            r#"{
              "sport": "run", "name": "Progression", "erg": true,
              "steps": [
                { "name": "Easy", "seconds": 900, "pace": "9:00" },
                { "name": "Build", "seconds": 600, "pace": "9:00", "toPace": "7:30" }
              ]
            }"#,
        );
        assert_eq!(plan.sport, PlanSport::Run);
        let nine_minute = 1_609.344 / 540.0;
        let seven_thirty = 1_609.344 / 450.0;
        assert!((plan.at(10.0).target - nine_minute).abs() < 1e-9, "9:00 per mile in m/s");
        assert!(!plan.uses_erg(), "a run never drives ERG even when the file says erg: true");
        // Interpolating speed, not pace: the midpoint is the mean of the two speeds,
        // 8:11/mi, not the 8:15/mi a pace-space ramp would give.
        let mid = plan.at(1200.0).target;
        assert!((mid - (nine_minute + seven_thirty) / 2.0).abs() < 1e-9);
        assert_eq!((1_609.344 / mid).round() as i64, 491, "midpoint pace is 8:11/mi");
    }

    const MILE: f64 = 1_609.344;

    #[test]
    fn distance_steps_end_by_distance() {
        let plan = decode(
            r#"{ "sport": "run", "steps": [ { "name": "Mile", "miles": 1, "pace": "8:00" }, { "seconds": 300, "pace": "10:00" } ] }"#,
        );
        assert_eq!(plan.steps[0].distance_meters, Some(MILE));
        assert!((plan.steps[0].duration - 480.0).abs() < 1e-9, "a mile at 8:00 is estimated at 480 s");
        assert_eq!(plan.total_duration(), 780.0);

        // Slower than planned: 600 s in and still short of the mile, so still the first step.
        let short = plan.cursor(600.0, 0.75 * MILE);
        assert_eq!(short.step_index, 0);
        assert!((short.remaining_meters.unwrap() - 0.25 * MILE).abs() < 1e-6);
        assert!((short.fraction_through_step - 0.75).abs() < 1e-9);
        assert!((short.remaining_in_step - 120.0).abs() < 1e-6, "the rest of the mile at its pace");
        assert!((short.remaining_in_plan - 420.0).abs() < 1e-6);

        // The mile done at 700 s: the timed step runs from there.
        let next = plan.cursor(700.0, MILE);
        assert_eq!((next.step_index, next.remaining_meters), (1, None));
        assert_eq!(next.remaining_in_step, 300.0);
        assert_eq!(plan.cursor(999.0, 2.0 * MILE).step_index, 1, "the timed step ignores distance");
        assert!(plan.cursor(1000.0, 2.0 * MILE).finished);
    }

    #[test]
    fn mixed_steps_start_where_the_last_one_ended() {
        let plan = decode(
            r#"{ "sport": "run", "steps": [
              { "seconds": 600, "pace": "10:00" },
              { "repeat": 2, "steps": [ { "miles": 0.25, "pace": "6:00" }, { "seconds": 120, "pace": "11:00" } ] }
            ] }"#,
        );
        assert_eq!(plan.steps.len(), 5);
        // The warmup ends at 600 s, a little short of a mile; the quarter counts from there.
        let warm = 0.9 * MILE;
        assert_eq!(plan.cursor(600.0, warm).step_index, 1);
        assert_eq!(plan.cursor(640.0, warm + 0.2 * MILE).step_index, 1);
        let recover = plan.cursor(660.0, warm + 0.25 * MILE);
        assert_eq!(recover.step_index, 2, "the quarter is done");
        assert_eq!(recover.elapsed_in_step, 0.0);
        assert_eq!(plan.cursor(779.0, warm + 0.4 * MILE).step_index, 2, "the recovery is two minutes, however far");
        assert_eq!(plan.cursor(780.0, warm + 0.4 * MILE).step_index, 3);
        assert_eq!(plan.cursor(840.0, warm + 0.65 * MILE).step_index, 4);
        assert!(plan.cursor(960.0, warm + MILE).finished);
        // A new workout with the same plan starts over.
        assert_eq!(plan.cursor(0.0, 0.0).step_index, 0);
        assert_eq!(plan.cursor(600.0, warm).step_index, 1);
    }

    #[test]
    fn a_distance_step_parks_with_the_belt() {
        let plan = decode(r#"{ "sport": "run", "steps": [ { "miles": 0.5, "pace": "9:00" } ] }"#);
        // Stopped on the belt: engine time and distance both hold, and so does the step.
        let parked = plan.cursor(200.0, 0.3 * MILE);
        assert_eq!(plan.cursor(200.0, 0.3 * MILE), parked);
        assert!(!parked.finished);
        assert!(plan.cursor(300.0, 0.5 * MILE).finished);
    }

    #[test]
    fn distance_ramps_interpolate_speed_over_distance() {
        let plan = decode(r#"{ "sport": "run", "steps": [ { "miles": 2, "pace": "9:00", "toPace": "7:30" } ] }"#);
        let (from, to) = (MILE / 540.0, MILE / 450.0);
        let mid = plan.cursor(500.0, MILE).target;
        assert!((mid - (from + to) / 2.0).abs() < 1e-9, "halfway along is the mean of the two speeds");
        // Between 15:00 (all at 7:30) and 18:00 (all at 9:00).
        assert!((900.0..1080.0).contains(&plan.steps[0].duration), "estimated {} s", plan.steps[0].duration);
    }

    #[test]
    fn meters_steps_are_track_reps() {
        let plan = decode(
            r#"{ "sport": "run", "steps": [
              { "repeat": 10, "steps": [ { "name": "400", "meters": 400, "pace": "5:47" }, { "name": "Jog", "seconds": 45, "pace": "9:30" } ] }
            ] }"#,
        );
        assert_eq!(plan.steps.len(), 20);
        assert_eq!((plan.steps[0].distance_meters, plan.steps[0].in_meters), (Some(400.0), true));
        assert_eq!((plan.steps[1].distance_meters, plan.steps[1].in_meters), (None, false));
        // 400 m at 5:47/mi (347 s per mile) is about 86 s.
        assert!((plan.steps[0].duration - 400.0 / MILE * 347.0).abs() < 1e-9);
        let rep = plan.cursor(60.0, 300.0);
        assert_eq!(rep.step_index, 0);
        assert!((rep.remaining_meters.unwrap() - 100.0).abs() < 1e-9);
        assert_eq!(plan.cursor(90.0, 400.0).step_index, 1, "the jog starts at 400 m");

        let miles = decode(r#"{ "sport": "run", "steps": [ { "miles": 1, "pace": "8:00" } ] }"#);
        assert!(!miles.steps[0].in_meters);
    }

    #[test]
    fn until_miles_runs_to_a_mark_in_the_workout() {
        let plan = decode(
            r#"{ "sport": "run", "steps": [
              { "seconds": 3000, "pace": "8:00" },
              { "name": "To 9", "untilMiles": 9, "pace": "7:30" },
              { "seconds": 300, "pace": "10:00" }
            ] }"#,
        );
        // Estimated from the warmup at its pace: 3000 s at 8:00 is 6.25 mi, so 2.75 mi to go.
        let to_nine = &plan.steps[1];
        assert_eq!(to_nine.until_meters, Some(9.0 * MILE));
        assert!((to_nine.distance_meters.unwrap() - 2.75 * MILE).abs() < 1e-6);
        assert!((to_nine.duration - 2.75 * 450.0).abs() < 1e-6);

        // Slower than planned: 6.4 mi when the timed step runs out, so the step is 2.6 mi.
        let begun = plan.cursor(3000.0, 6.4 * MILE);
        assert_eq!(begun.step_index, 1);
        assert!((begun.step.distance_meters.unwrap() - 2.6 * MILE).abs() < 1e-6);
        assert!((begun.remaining_meters.unwrap() - 2.6 * MILE).abs() < 1e-6);
        assert!((begun.remaining_in_step - 2.6 * 450.0).abs() < 1e-6, "the rest of the way at its pace");
        let halfway = plan.cursor(3600.0, 7.7 * MILE);
        assert_eq!(halfway.step_index, 1);
        assert!((halfway.fraction_through_step - 0.5).abs() < 1e-9);
        assert_eq!(plan.cursor(4200.0, 9.0 * MILE).step_index, 2, "done at 9 mi");
        assert!(plan.cursor(4500.0, 9.5 * MILE).finished);
    }

    #[test]
    fn a_plan_begun_partway_through_counts_from_there() {
        let plan = decode(
            r#"{ "sport": "run", "steps": [
              { "seconds": 600, "pace": "10:00" },
              { "miles": 1, "pace": "8:00" },
              { "untilMiles": 5, "pace": "9:00" }
            ] }"#,
        );
        // Picked up 30 minutes and 3 mi into a free run.
        plan.begin(1800.0, 3.0 * MILE);
        let first = plan.cursor(1800.0, 3.0 * MILE);
        assert_eq!((first.step_index, first.remaining_in_step), (0, 600.0));
        assert_eq!(plan.cursor(2399.0, 4.0 * MILE).step_index, 0, "the warmup is ten minutes from the start");
        // 1 mi from where the warmup ended at 3.9 mi; then on to the workout's 5 mi mark.
        assert_eq!(plan.cursor(2400.0, 3.9 * MILE).step_index, 1);
        let to_five = plan.cursor(2880.0, 4.9 * MILE);
        assert_eq!(to_five.step_index, 2);
        assert!((to_five.remaining_meters.unwrap() - 0.1 * MILE).abs() < 1e-6, "until marks are the workout's distance");
        assert!(plan.cursor(2940.0, 5.0 * MILE).finished);
        // A new workout with the same plan starts over.
        assert_eq!(plan.cursor(0.0, 0.0).step_index, 0);
    }

    #[test]
    fn until_miles_already_passed_is_skipped() {
        let plan = decode(
            r#"{ "sport": "run", "steps": [
              { "seconds": 600, "pace": "6:00" },
              { "untilMiles": 1, "pace": "9:00" },
              { "seconds": 300, "pace": "10:00" }
            ] }"#,
        );
        assert_eq!(plan.steps[1].distance_meters, Some(0.0), "the warmup is estimated past the mark");
        assert_eq!(plan.steps[1].duration, 0.0);
        // Past 1 mi when the warmup ends: straight on to the last step, timed from there.
        let past = plan.cursor(600.0, 1.2 * MILE);
        assert_eq!((past.step_index, past.elapsed_in_step), (2, 0.0));
        assert_eq!(plan.cursor(899.0, 2.0 * MILE).step_index, 2);
        assert!(plan.cursor(900.0, 2.0 * MILE).finished);

        // A plan that ends on a step already passed is over.
        let last = decode(r#"{ "sport": "run", "steps": [ { "miles": 2, "pace": "8:00" }, { "untilMiles": 2, "pace": "8:00" } ] }"#);
        assert!(!last.cursor(900.0, 1.9 * MILE).finished);
        assert!(last.cursor(960.0, 2.0 * MILE).finished);
    }

    #[test]
    fn until_miles_is_checked() {
        for (label, json) in [
            ("with seconds", r#"{ "sport": "run", "steps": [ { "seconds": 60, "untilMiles": 1, "pace": "8:00" } ] }"#),
            ("with miles", r#"{ "sport": "run", "steps": [ { "miles": 1, "untilMiles": 1, "pace": "8:00" } ] }"#),
            ("with meters", r#"{ "sport": "run", "steps": [ { "meters": 400, "untilMiles": 1, "pace": "8:00" } ] }"#),
            ("zero", r#"{ "sport": "run", "steps": [ { "untilMiles": 0, "pace": "8:00" } ] }"#),
            ("too far", r#"{ "sport": "run", "steps": [ { "untilMiles": 101, "pace": "8:00" } ] }"#),
            ("bike", r#"{ "sport": "bike", "steps": [ { "untilMiles": 1, "watts": 200 } ] }"#),
        ] {
            assert!(WorkoutPlan::parse(json, None).is_err(), "{label} should be rejected");
        }
    }

    #[test]
    fn meters_are_checked() {
        for (label, json) in [
            ("with miles", r#"{ "sport": "run", "steps": [ { "miles": 1, "meters": 400, "pace": "8:00" } ] }"#),
            ("with seconds", r#"{ "sport": "run", "steps": [ { "seconds": 60, "meters": 400, "pace": "8:00" } ] }"#),
            ("zero", r#"{ "sport": "run", "steps": [ { "meters": 0, "pace": "8:00" } ] }"#),
            ("too far", r#"{ "sport": "run", "steps": [ { "meters": 200000, "pace": "8:00" } ] }"#),
            ("bike", r#"{ "sport": "bike", "steps": [ { "meters": 400, "watts": 200 } ] }"#),
        ] {
            assert!(WorkoutPlan::parse(json, None).is_err(), "{label} should be rejected");
        }
    }

    #[test]
    fn miles_are_checked() {
        assert!(WorkoutPlan::parse(r#"{ "sport": "run", "steps": [ { "miles": 0.05, "pace": "8:00" } ] }"#, None).is_ok());
        for (label, json) in [
            ("both", r#"{ "sport": "run", "steps": [ { "seconds": 60, "miles": 1, "pace": "8:00" } ] }"#),
            ("zero", r#"{ "sport": "run", "steps": [ { "miles": 0, "pace": "8:00" } ] }"#),
            ("negative", r#"{ "sport": "run", "steps": [ { "miles": -1, "pace": "8:00" } ] }"#),
            ("too far", r#"{ "sport": "run", "steps": [ { "miles": 500, "pace": "8:00" } ] }"#),
            ("bike", r#"{ "sport": "bike", "steps": [ { "miles": 1, "watts": 200 } ] }"#),
        ] {
            assert!(WorkoutPlan::parse(json, None).is_err(), "{label} should be rejected");
        }
    }

    #[test]
    fn rejects_malformed_plans() {
        let bad = [
            ("missing sport", r#"{ "steps": [ { "seconds": 60, "watts": 100 } ] }"#),
            ("unknown sport", r#"{ "sport": "swim", "steps": [ { "seconds": 60, "watts": 100 } ] }"#),
            ("future version", r#"{ "version": 2, "sport": "bike", "steps": [ { "seconds": 60, "watts": 100 } ] }"#),
            ("no steps", r#"{ "sport": "bike", "steps": [] }"#),
            ("zero seconds", r#"{ "sport": "bike", "steps": [ { "seconds": 0, "watts": 100 } ] }"#),
            ("negative seconds", r#"{ "sport": "bike", "steps": [ { "seconds": -60, "watts": 100 } ] }"#),
            ("missing watts", r#"{ "sport": "bike", "steps": [ { "seconds": 60 } ] }"#),
            ("watts too high", r#"{ "sport": "bike", "steps": [ { "seconds": 60, "watts": 2400 } ] }"#),
            ("ramp end too high", r#"{ "sport": "bike", "steps": [ { "seconds": 60, "watts": 100, "toWatts": 2400 } ] }"#),
            ("pace in a bike step", r#"{ "sport": "bike", "steps": [ { "seconds": 60, "pace": "8:00" } ] }"#),
            ("watts in a run step", r#"{ "sport": "run", "steps": [ { "seconds": 60, "watts": 200 } ] }"#),
            ("missing pace", r#"{ "sport": "run", "steps": [ { "seconds": 60 } ] }"#),
            ("unparseable pace", r#"{ "sport": "run", "steps": [ { "seconds": 60, "pace": "eight" } ] }"#),
            ("pace seconds overflow", r#"{ "sport": "run", "steps": [ { "seconds": 60, "pace": "8:75" } ] }"#),
            ("pace too fast", r#"{ "sport": "run", "steps": [ { "seconds": 60, "pace": "2:00" } ] }"#),
            ("pace too slow", r#"{ "sport": "run", "steps": [ { "seconds": 60, "pace": "40:00" } ] }"#),
            ("huge pace", r#"{ "sport": "run", "steps": [ { "seconds": 60, "pace": "99999999999:00" } ] }"#),
            ("empty repeat block", r#"{ "sport": "bike", "steps": [ { "repeat": 3, "steps": [] } ] }"#),
            ("zero repeat", r#"{ "sport": "bike", "steps": [ { "repeat": 0, "steps": [ { "seconds": 60, "watts": 100 } ] } ] }"#),
            ("nested repeat", r#"{ "sport": "bike", "steps": [ { "repeat": 2, "steps": [ { "repeat": 2, "steps": [ { "seconds": 60, "watts": 100 } ] } ] } ] }"#),
            ("not json", "not json at all"),
        ];
        for (label, json) in bad {
            match WorkoutPlan::parse(json, None) {
                Ok(_) => panic!("{label} should have been rejected"),
                Err(e) => assert!(!e.to_string().is_empty(), "{label} reports why"),
            }
        }
        assert_eq!(
            WorkoutPlan::parse(r#"{ "sport": "bike", "steps": [ { "seconds": 60, "watts": 2400 } ] }"#, None).unwrap_err(),
            PlanError::Invalid("Step 1: 2400 W is outside 0…2000 W".into())
        );
    }

    // MARK: ERG driving

    const EPOCH: f64 = 1_700_000_000.0;

    const RAMP_JSON: &str = r#"
    {
      "sport": "bike",
      "erg": true,
      "steps": [
        { "name": "Ramp",   "seconds": 600, "watts": 100, "toWatts": 200 },
        { "name": "Free",   "seconds": 300, "watts": 150, "erg": false },
        { "name": "Steady", "seconds": 300, "watts": 253 }
      ]
    }"#;

    /// One tick: engine seconds and wall seconds advance together unless the engine is
    /// held, which is exactly how the app's workout tick calls the driver.
    fn tick(plan: &WorkoutPlan, driver: &PlanErgDriver, engine: f64, wall: Option<f64>, running: bool, manual: Option<bool>) -> ErgAction {
        driver.action(plan.at(engine), plan.sport, running, manual, EPOCH + wall.unwrap_or(engine))
    }

    fn run(plan: &WorkoutPlan, driver: &PlanErgDriver, engine: f64) -> ErgAction {
        tick(plan, driver, engine, None, true, None)
    }

    fn set(watts: i32) -> ErgAction {
        ErgAction::SetTarget { watts }
    }

    fn released(reason: &str) -> ErgAction {
        ErgAction::Release { reason: reason.into() }
    }

    #[test]
    fn erg_writes_on_step_boundaries_only() {
        let plan = decode(RAMP_JSON);
        let driver = PlanErgDriver::new();
        let mut writes = Vec::new();
        for step in 0..1200 {
            // 0…599.5 s at the app's 2 Hz tick.
            let t = f64::from(step) / 2.0;
            if let ErgAction::SetTarget { watts } = run(&plan, &driver, t) {
                writes.push((t, watts));
            }
        }
        assert_eq!(writes.first().map(|w| w.0), Some(0.0), "the first tick of a step writes immediately");
        let watts: Vec<i32> = writes.iter().map(|w| w.1).collect();
        assert_eq!(watts, (100..=200).step_by(5).collect::<Vec<_>>(), "a 100→200 W ramp writes every 5 W step once");
        assert!(driver.is_holding(), "the driver knows it owes a Stop");
    }

    #[test]
    fn erg_offset_moves_every_target_and_writes_at_once() {
        let plan = decode(r#"{ "sport": "bike", "steps": [ { "seconds": 60, "watts": 200 }, { "seconds": 60, "watts": 250 } ] }"#);
        let driver = PlanErgDriver::new();
        assert_eq!(run(&plan, &driver, 0.0), set(200));
        assert_eq!(driver.adjust_offset(5), 5);
        assert_eq!(driver.adjust_offset(5), 10);
        // Mid-step and a second after the last write: the rate limit doesn't hold it back.
        assert_eq!(run(&plan, &driver, 1.0), set(210));
        assert_eq!(run(&plan, &driver, 2.0), ErgAction::NoChange);
        assert_eq!(run(&plan, &driver, 60.0), set(260), "the offset carries into the next step");
        assert_eq!(driver.adjust_offset(-1000), -200, "the offset stops at -200 W");
        assert_eq!(run(&plan, &driver, 61.0), set(50));
        driver.reset_offset();
        assert_eq!(run(&plan, &driver, 62.0), set(250));
    }

    #[test]
    fn erg_rate_limits_ramps() {
        // 5 W per second: quantized target changes every tick-pair, so only the rate limit
        // keeps this off the control point.
        let plan = decode(r#"{ "sport": "bike", "erg": true, "steps": [ { "seconds": 60, "watts": 100, "toWatts": 400 } ] }"#);
        let driver = PlanErgDriver::new();
        let times: Vec<f64> = (0..120)
            .map(|step| f64::from(step) / 2.0)
            .filter(|&t| matches!(run(&plan, &driver, t), ErgAction::SetTarget { .. }))
            .collect();
        assert_eq!(times.len(), 12, "60 s of 2 Hz ticks write 12 times, not 120");
        assert!(times.windows(2).all(|w| w[1] - w[0] >= ERG_INTERVAL), "writes are at least 5 s apart: {times:?}");
    }

    #[test]
    fn erg_holds_through_an_engine_stop() {
        let plan = decode(RAMP_JSON);
        let driver = PlanErgDriver::new();
        for step in 0..200 {
            run(&plan, &driver, f64::from(step) / 2.0);
        }

        // Athlete stops: engine time freezes while the wall clock runs on.
        let wrote_while_held = (0..600)
            .any(|step| tick(&plan, &driver, 100.0, Some(100.0 + f64::from(step) / 2.0), false, None) != ErgAction::NoChange);
        assert!(!wrote_while_held, "a held engine writes nothing — the trainer keeps its last target");

        // Back on the pedals: the plan resumes from where it parked.
        let resumed = (0..120).find_map(|step| {
            let engine = 100.0 + f64::from(step) / 2.0;
            match tick(&plan, &driver, engine, Some(400.0 + engine), true, None) {
                ErgAction::SetTarget { watts } => Some(watts),
                _ => None,
            }
        });
        assert_eq!(resumed, Some(120), "the ramp resumes at the parked position");
    }

    #[test]
    fn erg_writes_first_target_before_pedaling() {
        let plan = decode(RAMP_JSON);
        let driver = PlanErgDriver::new();
        // Plan just started, rider not yet pedaling: the trainer still needs the step's
        // target now, not a stale manual value until the first stroke.
        let first = tick(&plan, &driver, 0.0, None, false, None);
        assert!(first != ErgAction::NoChange && driver.is_holding(), "the first target goes out before the engine runs, got {first:?}");
        assert_eq!(tick(&plan, &driver, 0.0, Some(10.0), false, None), ErgAction::NoChange, "once holding, a held engine writes nothing more");
    }

    #[test]
    fn erg_releases_for_free_ride_and_completion() {
        let plan = decode(RAMP_JSON);
        let driver = PlanErgDriver::new();
        run(&plan, &driver, 0.0);

        // Into the erg: false block.
        assert_eq!(run(&plan, &driver, 601.0), released("Free ride — ERG released"));
        assert_eq!(run(&plan, &driver, 650.0), ErgAction::NoChange, "the release happens once, not every tick");
        assert!(!driver.is_holding(), "nothing is owed after a release");

        // Out the other side, onto a steady target.
        assert_eq!(run(&plan, &driver, 901.0), set(255), "253 W quantizes to 255 W");

        // Past the end.
        assert_eq!(run(&plan, &driver, 1200.0), released("Plan complete — ERG released"));
        assert_eq!(run(&plan, &driver, 1300.0), ErgAction::NoChange, "a finished plan stays released");
        assert_eq!(driver.release("stop".into()), ErgAction::NoChange, "stopping a released plan sends nothing");
    }

    #[test]
    fn erg_manual_override_pauses_and_forces_through_steps() {
        let plan = decode(RAMP_JSON);
        let driver = PlanErgDriver::new();
        run(&plan, &driver, 0.0);

        // Toggled off mid-step, well before the free-ride block: pauses immediately,
        // not just at a step boundary.
        assert_eq!(tick(&plan, &driver, 60.0, None, true, Some(false)), released("ERG paused — tap to resume"));
        assert_eq!(tick(&plan, &driver, 65.0, None, true, Some(false)), ErgAction::NoChange, "the pause release happens once");

        assert_eq!(tick(&plan, &driver, 70.0, None, true, Some(true)), set(110), "resuming writes the current ramp target right away");

        // Forced on through what the file marks as a free-ride step.
        assert_eq!(tick(&plan, &driver, 650.0, None, true, Some(true)), set(150), "a manual override holds through erg: false");

        // Letting go of the override hands control back to the step's own flag — still
        // inside the free-ride block, so it releases.
        assert_eq!(run(&plan, &driver, 655.0), released("Free ride — ERG released"));
    }

    #[test]
    fn erg_never_drives_a_run() {
        let plan = decode(r#"{ "sport": "run", "erg": true, "steps": [ { "seconds": 600, "pace": "8:00" } ] }"#);
        let driver = PlanErgDriver::new();
        let quiet = (0..1400).all(|step| run(&plan, &driver, f64::from(step)) == ErgAction::NoChange);
        assert!(quiet, "a run never writes to the control point");
        assert!(!driver.is_holding(), "a run never holds the trainer");
    }

    // MARK: .zwo

    const ZWO: &str = r#"<workout_file>
        <author>Someone</author>
        <name>Sweet spot 2x10</name>
        <sportType>bike</sportType>
        <tags><tag name="SST"/></tags>
        <workout>
            <Warmup Duration="300" PowerLow="0.50" PowerHigh="0.75"/>
            <SteadyState Duration="600" Power="0.90" Cadence="90">
                <textevent timeoffset="0" message="Settle in"/>
            </SteadyState>
            <IntervalsT Repeat="2" OnDuration="60" OffDuration="30" OnPower="1.2" OffPower="0.5"/>
            <FreeRide Duration="120" FlatRoad="1"/>
            <Cooldown Duration="300" PowerLow="0.70" PowerHigh="0.40"/>
        </workout>
    </workout_file>"#;

    #[test]
    fn zwo_turns_fractions_of_ftp_into_watts() {
        let plan = WorkoutPlan::from_zwo(ZWO.to_string(), Some("file".into()), Some(250.0)).unwrap();
        assert_eq!(plan.name(), "Sweet spot 2x10");
        assert_eq!(plan.sport(), PlanSport::Bike);
        let steps = plan.steps();
        // Warm-up, steady, 2 × (on, off), free ride, cool-down.
        assert_eq!(steps.len(), 8);
        assert_eq!((steps[0].start_value, steps[0].end_value), (125.0, 188.0));
        assert_eq!(steps[1].start_value, 225.0);
        assert_eq!((steps[2].start_value, steps[3].start_value, steps[4].start_value), (300.0, 125.0, 300.0));
        assert!(steps[6].open && !steps[6].erg, "a free ride has no target");
        assert_eq!((steps[7].start_value, steps[7].end_value), (175.0, 100.0), "a cool-down runs from PowerLow to PowerHigh");
        assert_eq!(plan.total_duration(), 300.0 + 600.0 + 2.0 * 90.0 + 120.0 + 300.0);
        assert!(plan.uses_erg());
    }

    #[test]
    fn zwo_needs_an_ftp_and_a_bike() {
        let error = WorkoutPlan::from_zwo(ZWO.to_string(), None, None).unwrap_err();
        assert!(error.to_string().contains("FTP"), "{error}");
        let run = ZWO.replace("<sportType>bike</sportType>", "<sportType>run</sportType>");
        assert!(WorkoutPlan::from_zwo(run, None, Some(250.0)).is_err());
        let odd = ZWO.replace("<FreeRide Duration=\"120\" FlatRoad=\"1\"/>", "<Unknown Duration=\"5\"/>");
        assert!(WorkoutPlan::from_zwo(odd, None, Some(250.0)).unwrap_err().to_string().contains("Unknown"));
        assert!(WorkoutPlan::from_zwo("not xml <".into(), None, Some(250.0)).is_err());
    }
}
