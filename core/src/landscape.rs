//! How far the athlete has travelled through the Landscape panel's scenery. Display only:
//! nothing here reaches the recording or the push payload.
//!
//! Both sports move the scene by a speed integrated over time. A run uses the treadmill's
//! speed. A trainer reports power, not speed, so a ride uses the speed that power would
//! hold on a flat road — the same idea as Zwift's virtual speed, with fixed rider and bike
//! constants.

use std::sync::Mutex;

/// Rider plus bike, kg.
pub(crate) const MASS_KG: f64 = 85.0;
pub(crate) const GRAVITY: f64 = 9.81;
pub(crate) const ROLLING_RESISTANCE: f64 = 0.005;
/// Drag area of a rider on the hoods, m².
pub(crate) const DRAG_AREA_M2: f64 = 0.32;
pub(crate) const AIR_DENSITY: f64 = 1.225;
const DRIVETRAIN_EFFICIENCY: f64 = 0.975;
/// Longer gaps between updates are a stall (a sleeping laptop, a dropped link), not
/// riding, so they count as this long at most.
const MAX_STEP_SECONDS: f64 = 2.0;

/// Steady flat-road speed for `power_watts`: the `v` where the power at the wheel equals
/// rolling resistance plus aerodynamic drag, `P·η = v·(Crr·m·g + ½·ρ·CdA·v²)`.
#[uniffi::export]
pub fn virtual_speed_mps(power_watts: f64) -> f64 {
    if !(power_watts > 0.0) {
        return 0.0;
    }
    let wheel = power_watts * DRIVETRAIN_EFFICIENCY;
    let demand = |v: f64| v * (ROLLING_RESISTANCE * MASS_KG * GRAVITY + 0.5 * AIR_DENSITY * DRAG_AREA_M2 * v * v);
    // Demand is strictly increasing in v, so bisection always converges. 40 halvings of
    // a 0–40 m/s bracket is far below a millimetre per second.
    let (mut low, mut high) = (0.0, 40.0);
    for _ in 0..40 {
        let mid = (low + high) / 2.0;
        if demand(mid) < wheel { low = mid } else { high = mid }
    }
    (low + high) / 2.0
}

/// What the app reads off its live state for one landscape update.
#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct TravelInput {
    /// Seconds on any monotonic clock.
    pub now: f64,
    /// The treadmill's distance readout, when there is one.
    pub distance_meters: Option<f64>,
    pub speed_mps: Option<f64>,
    pub power_watts: Option<f64>,
}

#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct Travel {
    pub meters: f64,
    pub speed_mps: f64,
}

#[derive(Debug, Default)]
struct State {
    meters: f64,
    last_now: Option<f64>,
    /// Treadmill distance at the previous update, so the scene advances by the
    /// treadmill's delta and never jumps when its readout restarts from zero.
    last_machine: Option<f64>,
}

/// Distance through the scenery, only ever moving forward.
#[derive(Debug, Default, uniffi::Object)]
pub struct LandscapeTravel {
    state: Mutex<State>,
}

#[uniffi::export]
impl LandscapeTravel {
    #[uniffi::constructor]
    pub fn new() -> Self {
        Self::default()
    }

    /// Back to the start of the scenery, for a new workout.
    pub fn reset(&self) {
        *self.state.lock().unwrap() = State::default();
    }

    /// Every sport moves the scene the same way: a speed integrated over time, so it glides
    /// at 2 Hz instead of jumping by the treadmill's whole-metre distance steps. A run uses
    /// the treadmill's (or footpod's) speed; a ride the virtual speed of its power. A
    /// distance readout with no speed beside it is followed by its delta. With none, the
    /// scene holds.
    pub fn update(&self, input: TravelInput) -> Travel {
        let mut s = self.state.lock().unwrap();
        let dt = s.last_now.map_or(0.0, |last| (input.now - last).clamp(0.0, MAX_STEP_SECONDS));
        s.last_now = Some(input.now);

        let previous = s.last_machine;
        s.last_machine = input.distance_meters;
        let speed = if let Some(speed) = input.speed_mps {
            let speed = speed.max(0.0);
            s.meters += speed * dt;
            speed
        } else if let Some(machine) = input.distance_meters {
            // A readout that went backwards was reset (a new workout, a console reset):
            // take it as the new baseline instead of travelling backwards.
            if let Some(previous) = previous {
                if machine > previous {
                    s.meters += machine - previous;
                }
            }
            0.0
        } else {
            let speed = virtual_speed_mps(input.power_watts.unwrap_or(0.0));
            s.meters += speed * dt;
            speed
        };
        Travel { meters: s.meters, speed_mps: speed }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn at(now: f64, distance: Option<f64>, speed: Option<f64>, power: Option<f64>) -> TravelInput {
        TravelInput { now, distance_meters: distance, speed_mps: speed, power_watts: power }
    }

    #[test]
    fn virtual_speed_is_plausible_and_increasing() {
        assert_eq!(virtual_speed_mps(0.0), 0.0);
        assert_eq!(virtual_speed_mps(-50.0), 0.0);
        assert_eq!(virtual_speed_mps(f64::NAN), 0.0);
        let kmh = |watts: f64| virtual_speed_mps(watts) * 3.6;
        assert!((30.0..38.0).contains(&kmh(200.0)), "200 W gave {} km/h", kmh(200.0));
        assert!(kmh(100.0) < kmh(200.0) && kmh(200.0) < kmh(400.0));
    }

    #[test]
    fn a_run_integrates_treadmill_speed() {
        let travel = LandscapeTravel::new();
        assert_eq!(travel.update(at(0.0, Some(100.0), Some(3.0), None)).meters, 0.0);
        // Half a second at 3 m/s is 1.5 m, whatever the whole-metre distance readout says.
        assert_eq!(travel.update(at(0.5, Some(100.0), Some(3.0), None)).meters, 1.5);
        let reading = travel.update(at(1.0, Some(103.0), Some(3.0), None));
        assert_eq!(reading.meters, 3.0);
        assert_eq!(reading.speed_mps, 3.0);
    }

    #[test]
    fn distance_alone_follows_its_delta() {
        let travel = LandscapeTravel::new();
        assert_eq!(travel.update(at(0.0, Some(100.0), None, None)).meters, 0.0, "first reading is the baseline");
        assert_eq!(travel.update(at(1.0, Some(103.0), None, None)).meters, 3.0);
        // The readout restarts at a new workout: no jump, no going backwards.
        assert_eq!(travel.update(at(2.0, Some(0.0), None, None)).meters, 3.0);
        assert_eq!(travel.update(at(3.0, Some(3.0), None, None)).meters, 6.0);
    }

    #[test]
    fn a_ride_integrates_virtual_speed_and_caps_stalls() {
        let travel = LandscapeTravel::new();
        travel.update(at(0.0, None, None, Some(200.0)));
        let one_second = travel.update(at(1.0, None, None, Some(200.0))).meters;
        assert!((one_second - virtual_speed_mps(200.0)).abs() < 1e-9);
        // A minute-long gap counts as two seconds, not sixty.
        let after_gap = travel.update(at(61.0, None, None, Some(200.0))).meters;
        assert!((after_gap - 3.0 * virtual_speed_mps(200.0)).abs() < 1e-9);
        assert_eq!(travel.update(at(62.0, None, None, Some(0.0))).speed_mps, 0.0, "coasting holds the scene");
    }

    #[test]
    fn reset_returns_to_the_start() {
        let travel = LandscapeTravel::new();
        travel.update(at(0.0, None, None, Some(250.0)));
        travel.update(at(1.0, None, None, Some(250.0)));
        travel.reset();
        assert_eq!(travel.update(at(5.0, None, None, Some(250.0))).meters, 0.0);
    }
}
