//! The power readout: the mean of the last 3 seconds of power readings, as head units
//! show it. Trainers report every crank stroke, so the raw value jumps by tens of watts
//! from one packet to the next. Display only: ERG, the engine clock, the recording and the
//! FTP estimate all use the raw readings.

use std::collections::VecDeque;
use std::sync::Mutex;

/// How far back the readout averages.
pub const POWER_WINDOW_SECONDS: f64 = 3.0;

#[derive(Debug, Default, uniffi::Object)]
pub struct PowerSmoother {
    /// `(now, watts)` for each reading inside the window, oldest first.
    readings: Mutex<VecDeque<(f64, f64)>>,
}

#[uniffi::export]
impl PowerSmoother {
    #[uniffi::constructor]
    pub fn new() -> Self {
        Self::default()
    }

    /// One power reading. `now` is any monotonic clock in seconds.
    pub fn add(&self, now: f64, watts: f64) {
        let mut readings = self.readings.lock().unwrap();
        readings.push_back((now, watts));
        Self::trim(&mut readings, now);
    }

    /// The mean of the readings from the last 3 seconds: 0 once a sensor has gone quiet
    /// that long, so a dropped power meter does not leave its last value on screen.
    pub fn watts(&self, now: f64) -> f64 {
        let mut readings = self.readings.lock().unwrap();
        Self::trim(&mut readings, now);
        if readings.is_empty() {
            return 0.0;
        }
        readings.iter().map(|(_, w)| w).sum::<f64>() / readings.len() as f64
    }

    pub fn reset(&self) {
        self.readings.lock().unwrap().clear();
    }
}

impl PowerSmoother {
    fn trim(readings: &mut VecDeque<(f64, f64)>, now: f64) {
        while readings.front().is_some_and(|(t, _)| now - t >= POWER_WINDOW_SECONDS) {
            readings.pop_front();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn averages_the_last_three_seconds() {
        let power = PowerSmoother::new();
        assert_eq!(power.watts(0.0), 0.0, "nothing yet");
        power.add(0.0, 200.0);
        power.add(1.0, 300.0);
        power.add(2.0, 250.0);
        assert_eq!(power.watts(2.0), 250.0);
        power.add(3.0, 350.0);
        assert_eq!(power.watts(3.0), 300.0, "the reading at 0 s has left the window");
    }

    #[test]
    fn a_quiet_sensor_fades_to_zero() {
        let power = PowerSmoother::new();
        power.add(10.0, 400.0);
        assert_eq!(power.watts(12.5), 400.0);
        assert_eq!(power.watts(13.0), 0.0);
        power.add(14.0, 100.0);
        power.reset();
        assert_eq!(power.watts(14.0), 0.0);
    }
}
