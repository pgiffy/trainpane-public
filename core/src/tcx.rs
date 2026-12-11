//! Garmin TCX v2 export of a recorded workout, for uploading by hand to Strava, Garmin
//! Connect or intervals.icu. A port of the site backend's `tcxEncoder.js`, so a file
//! saved here carries the same streams Strava gets from a queued push.
//!
//! Schema: http://www8.garmin.com/xmlschemas/TrainingCenterDatabasev2.xsd
//! Strava's notes: https://developers.strava.com/docs/uploads/#TCX — power and running
//! cadence are read from the TPX extension, not the base schema.

use crate::recording::{WorkoutPushPayload, WorkoutSample};

fn tcx_sport(sport_type: &str) -> &'static str {
    match sport_type {
        "Run" | "VirtualRun" => "Running",
        "Ride" | "VirtualRide" => "Biking",
        _ => "Other",
    }
}

/// `start_date_utc` plus `seconds`, as `YYYY-MM-DDTHH:MM:SSZ`.
fn utc_at(start_unix: i64, seconds: i64) -> String {
    format!("{}Z", crate::recording::civil_datetime(start_unix + seconds))
}

/// Cumulative distance integrated from each sample's speed over the gap to the previous
/// sample's `t`, not an assumed 1 Hz: decimated series have uneven gaps.
fn cumulative_distance(samples: &[WorkoutSample]) -> Vec<f64> {
    let mut distance = 0.0;
    let mut last_t: Option<i64> = None;
    samples
        .iter()
        .map(|sample| {
            if let Some(t) = last_t {
                distance += sample.speed_mps * (sample.t - t) as f64;
            }
            last_t = Some(sample.t);
            distance
        })
        .collect()
}

/// Zero on a sample means "no reading", so those fields are left out rather than plotted
/// as a false zero.
fn trackpoint(out: &mut String, sample: &WorkoutSample, distance: f64, start_unix: i64, sport: &str) {
    out.push_str("      <Trackpoint>\n");
    out.push_str(&format!("        <Time>{}</Time>\n", utc_at(start_unix, sample.t)));
    out.push_str(&format!("        <DistanceMeters>{distance:.2}</DistanceMeters>\n"));
    if sample.heart_rate_bpm > 0.0 {
        out.push_str(&format!("        <HeartRateBpm><Value>{}</Value></HeartRateBpm>\n", sample.heart_rate_bpm.round() as i64));
    }
    // Base-schema <Cadence> is bike crank RPM (max 254); running cadence goes in the TPX
    // extension's <RunCadence>, which is where Strava reads it.
    if sport == "Biking" && sample.cadence_rpm > 0.0 {
        out.push_str(&format!("        <Cadence>{}</Cadence>\n", sample.cadence_rpm.min(254.0).round() as i64));
    }
    let run_cadence = sport == "Running" && sample.cadence_rpm > 0.0;
    let watts = sample.power_watts > 0.0;
    if run_cadence || watts {
        out.push_str("        <Extensions>\n");
        out.push_str("          <TPX xmlns=\"http://www.garmin.com/xmlschemas/ActivityExtension/v2\">\n");
        if watts {
            out.push_str(&format!("            <Watts>{}</Watts>\n", sample.power_watts.round() as i64));
        }
        if run_cadence {
            out.push_str(&format!("            <RunCadence>{}</RunCadence>\n", sample.cadence_rpm.round() as i64));
        }
        out.push_str("          </TPX>\n");
        out.push_str("        </Extensions>\n");
    }
    out.push_str("      </Trackpoint>\n");
}

/// A complete TCX document for one workout. The schema requires at least one trackpoint,
/// so callers only offer export for a recording that has samples.
pub(crate) fn encode(payload: &WorkoutPushPayload, start_unix: i64) -> String {
    let sport = tcx_sport(&payload.sport_type);
    let distances = cumulative_distance(&payload.samples);
    let total_distance = distances.last().copied().unwrap_or(0.0);
    let total_seconds = if payload.elapsed_time > 0 {
        payload.elapsed_time
    } else {
        payload.samples.last().map_or(0, |s| s.t)
    };
    let start = utc_at(start_unix, 0);

    // Element order follows the schema exactly (Activity: Id, Lap; Lap: TotalTimeSeconds,
    // DistanceMeters, Calories, Intensity, TriggerMethod, Track). Calories is required
    // with nothing behind it, so it is 0; Strava estimates its own.
    let mut out = String::new();
    out.push_str("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
    out.push_str("<TrainingCenterDatabase xmlns=\"http://www.garmin.com/xmlschemas/TrainingCenterDatabase/v2\">\n");
    out.push_str("  <Activities>\n");
    out.push_str(&format!("    <Activity Sport=\"{sport}\">\n"));
    out.push_str(&format!("      <Id>{start}</Id>\n"));
    out.push_str(&format!("      <Lap StartTime=\"{start}\">\n"));
    out.push_str(&format!("        <TotalTimeSeconds>{total_seconds}</TotalTimeSeconds>\n"));
    out.push_str(&format!("        <DistanceMeters>{total_distance:.2}</DistanceMeters>\n"));
    out.push_str("        <Calories>0</Calories>\n");
    out.push_str("        <Intensity>Active</Intensity>\n");
    out.push_str("        <TriggerMethod>Manual</TriggerMethod>\n");
    out.push_str("        <Track>\n");
    for (sample, distance) in payload.samples.iter().zip(distances) {
        trackpoint(&mut out, sample, distance, start_unix, sport);
    }
    out.push_str("        </Track>\n");
    out.push_str("      </Lap>\n");
    out.push_str("    </Activity>\n");
    out.push_str("  </Activities>\n");
    out.push_str("</TrainingCenterDatabase>\n");
    out
}

#[cfg(test)]
mod tests {
    use crate::recording::{SampleInput, WorkoutMode, WorkoutRecording};

    fn input(t: f64, speed: Option<f64>, power: Option<f64>, heart: Option<f64>, cadence: Option<f64>) -> SampleInput {
        SampleInput {
            elapsed_seconds: t,
            engine_seconds: t,
            distance_meters: 0.0,
            speed_mps: speed,
            power_watts: power,
            heart_rate_bpm: heart,
            cadence_rpm: cadence,
            incline_percent: None,
            engine_running: true,
        }
    }

    #[test]
    fn ride_carries_power_hr_and_crank_cadence() {
        let recording = WorkoutRecording::new(WorkoutMode::Biking, 1_700_000_000.0, 0, "id".into());
        recording.append(input(0.0, Some(10.0), Some(200.0), Some(140.0), Some(90.0)));
        recording.append(input(2.0, Some(10.0), Some(0.0), None, Some(300.0)));
        let tcx = recording.tcx();
        assert!(tcx.contains("<Activity Sport=\"Biking\">"));
        assert!(tcx.contains("<Id>2023-11-14T22:13:20Z</Id>"));
        assert!(tcx.contains("<Time>2023-11-14T22:13:22Z</Time>"), "trackpoints sit at start + t");
        assert!(tcx.contains("<DistanceMeters>20.00</DistanceMeters>"), "speed integrated over the 2 s gap");
        assert!(tcx.contains("<Watts>200</Watts>"));
        assert_eq!(tcx.matches("<Watts>").count(), 1, "a zero reading is left out");
        assert!(tcx.contains("<HeartRateBpm><Value>140</Value></HeartRateBpm>"));
        assert!(tcx.contains("<Cadence>90</Cadence>"));
        assert!(tcx.contains("<Cadence>254</Cadence>"), "crank cadence clamps to the schema's max");
        assert!(!tcx.contains("RunCadence"));
    }

    #[test]
    fn run_cadence_goes_in_the_extension_and_swim_is_other() {
        let run = WorkoutRecording::new(WorkoutMode::Running, 0.0, 0, "id".into());
        run.append(input(0.0, Some(3.0), None, None, Some(170.0)));
        let tcx = run.tcx();
        assert!(tcx.contains("<Activity Sport=\"Running\">"));
        assert!(tcx.contains("<RunCadence>170</RunCadence>"));
        assert!(!tcx.contains("<Cadence>"));

        let swim = WorkoutRecording::new(WorkoutMode::MockSwim, 0.0, 0, "id".into());
        swim.append(input(0.0, None, None, Some(130.0), None));
        assert!(swim.tcx().contains("<Activity Sport=\"Other\">"));
    }

    #[test]
    fn export_keeps_every_sample() {
        let recording = WorkoutRecording::new(WorkoutMode::Biking, 0.0, 0, "id".into());
        for t in 0..5_000 {
            recording.append(input(f64::from(t), None, Some(150.0), None, None));
        }
        assert_eq!(recording.tcx().matches("<Trackpoint>").count(), 5_000, "not decimated like the push");
    }
}
