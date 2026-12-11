//! Virtual gearing: when ERG is off, the trainer runs in FTMS simulation mode and the
//! rider shifts through gears the app makes up, as on a road bike.
//!
//! Gear `k` means the virtual wheel turns `k` times as fast as the trainer's for the same
//! pedalling. Riding at speed `v` in that gear should cost what riding at `k·v` on a flat
//! road does, so the force at the trainer's wheel is `k·F(k·v)`, with `F` the flat-road
//! resistance of `landscape` (rolling plus drag). The trainer applies its own resistance
//! for the grade it's sent, so each update sends the grade that makes up the difference
//! at the speed the trainer reports: `m·g·Δgrade = k·F(k·v) − F(v)`. Shifting up is
//! steeper; gear 1 on a slow spin goes slightly downhill.

use crate::landscape::{AIR_DENSITY, DRAG_AREA_M2, GRAVITY, MASS_KG, ROLLING_RESISTANCE};

pub const GEAR_COUNT: u8 = 24;
/// Where every ride starts: close to riding the trainer with no gearing at all.
pub const DEFAULT_GEAR: u8 = 12;
/// The easiest and hardest gears, as multiples of the trainer's own wheel speed.
const LOWEST_RATIO: f64 = 0.5;
const HIGHEST_RATIO: f64 = 2.0;
/// Trainers clamp grades to their own range; this keeps the request sensible.
const GRADE_LIMIT_PERCENT: f64 = 20.0;

/// The gear's speed multiple, spaced evenly in proportion from gear 1 to the top.
#[uniffi::export]
pub fn virtual_gear_ratio(gear: u8) -> f64 {
    let step = (gear.clamp(1, GEAR_COUNT) - 1) as f64 / (GEAR_COUNT - 1) as f64;
    LOWEST_RATIO * (HIGHEST_RATIO / LOWEST_RATIO).powf(step)
}

/// The grade, in percent, to send the trainer for `gear` while its wheel turns at
/// `trainer_speed_mps`.
#[uniffi::export]
pub fn virtual_gear_grade(gear: u8, trainer_speed_mps: f64) -> f64 {
    let k = virtual_gear_ratio(gear);
    let v = trainer_speed_mps.max(0.0);
    let road = |speed: f64| ROLLING_RESISTANCE * MASS_KG * GRAVITY + 0.5 * AIR_DENSITY * DRAG_AREA_M2 * speed * speed;
    let extra = k * road(k * v) - road(v);
    (extra / (MASS_KG * GRAVITY) * 100.0).clamp(-GRADE_LIMIT_PERCENT, GRADE_LIMIT_PERCENT)
}

#[uniffi::export]
pub fn virtual_gear_count() -> u8 {
    GEAR_COUNT
}

#[uniffi::export]
pub fn virtual_gear_default() -> u8 {
    DEFAULT_GEAR
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn gears_run_from_half_to_double_the_trainer() {
        assert!((virtual_gear_ratio(1) - 0.5).abs() < 1e-9);
        assert!((virtual_gear_ratio(GEAR_COUNT) - 2.0).abs() < 1e-9);
        assert!((virtual_gear_ratio(DEFAULT_GEAR) - 1.0).abs() < 0.05, "the default is close to no gearing");
        for gear in 1..GEAR_COUNT {
            assert!(virtual_gear_ratio(gear + 1) > virtual_gear_ratio(gear));
        }
        assert_eq!(virtual_gear_ratio(0), virtual_gear_ratio(1));
        assert_eq!(virtual_gear_ratio(200), virtual_gear_ratio(GEAR_COUNT));
    }

    #[test]
    fn higher_gears_are_steeper() {
        let v = 9.0;
        for gear in 1..GEAR_COUNT {
            assert!(virtual_gear_grade(gear + 1, v) > virtual_gear_grade(gear, v), "gear {gear}");
        }
        assert!(virtual_gear_grade(1, v) < 0.0, "the lowest gear is easier than the road");
        assert!(virtual_gear_grade(GEAR_COUNT, v) > 5.0);
    }

    #[test]
    fn the_grade_makes_up_the_geared_road() {
        // Power at the trainer's wheel with the grade added equals flat-road power at the
        // geared speed.
        let (gear, v) = (18, 8.0);
        let k = virtual_gear_ratio(gear);
        let road = |speed: f64| speed * (ROLLING_RESISTANCE * MASS_KG * GRAVITY + 0.5 * AIR_DENSITY * DRAG_AREA_M2 * speed * speed);
        let at_trainer = road(v) + v * MASS_KG * GRAVITY * virtual_gear_grade(gear, v) / 100.0;
        assert!((at_trainer - road(k * v)).abs() < 1e-6);
    }

    #[test]
    fn grades_stay_in_range_and_standing_still_is_tame() {
        assert!(virtual_gear_grade(GEAR_COUNT, 30.0) <= 20.0);
        assert!(virtual_gear_grade(1, 30.0) >= -20.0);
        assert!(virtual_gear_grade(GEAR_COUNT, 0.0).abs() < 1.0);
    }
}
