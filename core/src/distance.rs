//! The one distance readout: the treadmill's own FTMS total when it sends one, otherwise
//! distance integrated from speed. It counts from when the link came up — a treadmill's
//! total can be its lifetime odometer (a KICKR RUN reports hundreds of miles) — and from
//! the workout's start during a workout, and never jumps backwards when the treadmill's
//! counter resets or, during a workout, the link drops.

use std::sync::Mutex;

#[derive(Debug, Clone, Copy, PartialEq, uniffi::Record)]
pub struct DistanceReading {
    pub meters: f64,
    /// True when `meters` comes from the machine's total-distance field, false when it is
    /// integrated from speed because the machine does not send one.
    pub from_machine: bool,
}

#[derive(Debug, Default)]
struct State {
    last_sample: Option<f64>,
    /// Distance integrated from speed — the fallback when the machine sends no total.
    calculated: f64,
    /// Machine total where counting started (link up or workout start), the last machine
    /// total seen, and distance banked across a console reset or a dropped link.
    machine_base: Option<f64>,
    machine_last: Option<f64>,
    machine_carried: f64,
    /// What the readout currently shows.
    meters: f64,
}

#[derive(Debug, Default, uniffi::Object)]
pub struct DistanceTracker {
    state: Mutex<State>,
}

#[uniffi::export]
impl DistanceTracker {
    #[uniffi::constructor]
    pub fn new() -> Self {
        Self::default()
    }

    /// One treadmill packet. `now` is any monotonic clock in seconds; `speed_mps` is this
    /// packet's speed, which covers the time since the previous packet.
    pub fn track(&self, now: f64, speed_mps: f64, machine_meters: Option<f64>) -> DistanceReading {
        let mut s = self.state.lock().unwrap();
        if let Some(last) = s.last_sample {
            s.calculated += speed_mps * (now - last);
        }
        s.last_sample = Some(now);
        let reading = match machine_meters {
            Some(raw) => {
                // The first total after link up or a workout start is the zero point.
                let base = s.machine_base.unwrap_or(raw);
                match s.machine_last {
                    Some(last) if raw < last => {
                        // The console reset its counter.
                        s.machine_carried += last - base;
                        s.machine_base = Some(raw);
                        log::warn!("Treadmill distance counter went back from {last} m to {raw} m; carrying {:.0} m", s.machine_carried);
                    }
                    _ => s.machine_base = Some(base),
                }
                s.meters = s.machine_carried + raw - s.machine_base.unwrap_or(raw);
                s.machine_last = Some(raw);
                DistanceReading { meters: s.meters, from_machine: true }
            }
            None => {
                s.meters = s.machine_carried + s.calculated;
                DistanceReading { meters: s.meters, from_machine: false }
            }
        };
        reading
    }

    /// The link carrying distance dropped. A workout keeps its distance — what the machine
    /// counted so far is banked and the next reading starts a fresh base — otherwise the
    /// readout clears. Returns what the readout should now show.
    pub fn link_lost(&self, workout_active: bool) -> f64 {
        let mut s = self.state.lock().unwrap();
        s.last_sample = None;
        if workout_active {
            if let (Some(last), Some(base)) = (s.machine_last, s.machine_base) {
                s.machine_carried += last - base;
            }
        } else {
            s.calculated = 0.0;
            s.machine_carried = 0.0;
            s.meters = 0.0;
        }
        s.machine_base = None;
        s.machine_last = None;
        s.meters
    }

    /// Zeroes the distance so it counts from now, from either source.
    pub fn start_workout(&self) {
        let mut s = self.state.lock().unwrap();
        s.calculated = 0.0;
        s.machine_base = None;
        s.machine_carried = 0.0;
        s.meters = 0.0;
    }

    /// The readout carries on counting from the workout's total, so stopping a workout
    /// never makes the distance jump. Nothing to reset; kept so the app's workout
    /// lifecycle reads the same on both ends.
    pub fn end_workout(&self) {}
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn outside_a_workout_counts_from_link_up_not_the_odometer() {
        let t = DistanceTracker::new();
        // A KICKR RUN's total is its lifetime odometer: ~200 miles here.
        assert_eq!(t.track(0.0, 3.0, Some(330_000.0)), DistanceReading { meters: 0.0, from_machine: true });
        assert_eq!(t.track(1.0, 3.0, Some(330_003.0)).meters, 3.0);
        // A new link starts from zero again.
        assert_eq!(t.link_lost(false), 0.0);
        assert_eq!(t.track(5.0, 3.0, Some(331_000.0)).meters, 0.0);
    }

    #[test]
    fn stopping_a_workout_keeps_counting_from_its_total() {
        let t = DistanceTracker::new();
        t.start_workout();
        t.track(0.0, 3.0, Some(1_000.0));
        assert_eq!(t.track(1.0, 3.0, Some(1_500.0)).meters, 500.0);
        t.end_workout();
        assert_eq!(t.track(2.0, 3.0, Some(1_510.0)).meters, 510.0);
    }

    #[test]
    fn a_workout_counts_from_its_start() {
        let t = DistanceTracker::new();
        t.track(0.0, 3.0, Some(5_000.0));
        t.start_workout();
        assert_eq!(t.track(1.0, 3.0, Some(5_000.0)).meters, 0.0);
        assert_eq!(t.track(2.0, 3.0, Some(5_120.0)).meters, 120.0);
    }

    #[test]
    fn a_console_reset_never_runs_the_workout_backwards() {
        let t = DistanceTracker::new();
        t.start_workout();
        t.track(0.0, 3.0, Some(1_000.0));
        assert_eq!(t.track(1.0, 3.0, Some(1_400.0)).meters, 400.0);
        assert_eq!(t.track(2.0, 3.0, Some(0.0)).meters, 400.0, "counter reset banks what was counted");
        assert_eq!(t.track(3.0, 3.0, Some(50.0)).meters, 450.0);
    }

    #[test]
    fn a_dropped_link_keeps_workout_distance_but_clears_otherwise() {
        let t = DistanceTracker::new();
        t.start_workout();
        t.track(0.0, 3.0, Some(1_000.0));
        t.track(1.0, 3.0, Some(1_300.0));
        assert_eq!(t.link_lost(true), 300.0);
        // The reconnected machine may report any total; it becomes the new base.
        assert_eq!(t.track(10.0, 3.0, Some(9_000.0)).meters, 300.0);
        assert_eq!(t.track(11.0, 3.0, Some(9_010.0)).meters, 310.0);

        let idle = DistanceTracker::new();
        idle.track(0.0, 3.0, None);
        idle.track(10.0, 3.0, None);
        assert_eq!(idle.link_lost(false), 0.0);
    }

    #[test]
    fn without_a_machine_total_distance_integrates_speed() {
        let t = DistanceTracker::new();
        t.start_workout();
        assert_eq!(t.track(0.0, 3.0, None), DistanceReading { meters: 0.0, from_machine: false });
        assert_eq!(t.track(2.0, 3.0, None).meters, 6.0);
        assert_eq!(t.track(3.0, 4.0, None).meters, 10.0, "each packet's speed covers the gap before it");
    }
}
