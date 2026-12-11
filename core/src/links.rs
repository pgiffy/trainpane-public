//! What happens when a device's link goes down. A drop the athlete didn't ask for, during
//! a workout, is waited out: the app reconnects, the workout carries on, and only after
//! [`GIVE_UP_SECONDS`] does the device count as gone. A trainer that drops while manual
//! ERG holds it goes back to the same watts when it returns. The apps own the Bluetooth
//! calls; this decides, the same for both, and is tested here.

use std::collections::BTreeMap;
use std::sync::Mutex;

/// How long a dropped device is waited for.
pub const GIVE_UP_SECONDS: f64 = 300.0;
/// Pause between connection attempts that fail outright while waiting.
pub const RETRY_SECONDS: f64 = 3.0;

/// [`GIVE_UP_SECONDS`], for the apps' log lines.
#[uniffi::export]
pub fn link_give_up_seconds() -> f64 {
    GIVE_UP_SECONDS
}

#[derive(Debug, Default)]
struct State {
    /// Device id → when it dropped.
    waiting: BTreeMap<String, f64>,
    resume_manual_erg: bool,
}

#[derive(Debug, Default, uniffi::Object)]
pub struct LinkSupervisor {
    state: Mutex<State>,
}

#[uniffi::export]
impl LinkSupervisor {
    #[uniffi::constructor]
    pub fn new() -> Self {
        Self::default()
    }

    /// A link went down. `dropped`: the device or the radio ended it, not the athlete or
    /// the app. True when the app should reconnect and keep the workout going.
    pub fn link_lost(&self, id: String, dropped: bool, workout_active: bool, now: f64) -> bool {
        let mut s = self.state.lock().unwrap();
        if dropped && workout_active {
            // A second drop while still waiting keeps the first deadline.
            s.waiting.entry(id).or_insert(now);
            true
        } else {
            s.waiting.remove(&id);
            false
        }
    }

    /// The trainer carrying the control point went down. Manual ERG (no plan) that was
    /// holding comes back on with it, but only after a drop mid-workout.
    pub fn trainer_lost(&self, dropped: bool, workout_active: bool, erg_engaged: bool, plan_running: bool) {
        if dropped && workout_active && erg_engaged && !plan_running {
            self.state.lock().unwrap().resume_manual_erg = true;
        }
    }

    /// The link is up. When the device was being waited for, the seconds it was away.
    pub fn link_up(&self, id: String, now: f64) -> Option<f64> {
        self.state.lock().unwrap().waiting.remove(&id).map(|since| (now - since).max(0.0))
    }

    /// A connection attempt failed. While the device is still being waited for, the
    /// seconds before trying again; otherwise `None`, and it's disconnected.
    pub fn connect_failed(&self, id: String, now: f64) -> Option<f64> {
        let mut s = self.state.lock().unwrap();
        match s.waiting.get(&id) {
            Some(&since) if now - since < GIVE_UP_SECONDS => Some(RETRY_SECONDS),
            Some(_) => {
                s.waiting.remove(&id);
                None
            }
            None => None,
        }
    }

    /// The athlete disconnected the device: stop waiting for it.
    pub fn cancel(&self, id: String) {
        self.state.lock().unwrap().waiting.remove(&id);
    }

    pub fn is_waiting(&self, id: String) -> bool {
        self.state.lock().unwrap().waiting.contains_key(&id)
    }

    /// Devices whose wait has run out, no longer waited for: the app disconnects them.
    pub fn expired(&self, now: f64) -> Vec<String> {
        let mut s = self.state.lock().unwrap();
        let gone: Vec<String> = s.waiting.iter().filter(|(_, &since)| now - since >= GIVE_UP_SECONDS).map(|(id, _)| id.clone()).collect();
        for id in &gone {
            s.waiting.remove(id);
        }
        gone
    }

    /// Whether the workout has nothing left to drive it: no live link and nothing being
    /// waited for.
    pub fn workout_should_end(&self, live_links: u32) -> bool {
        live_links == 0 && self.state.lock().unwrap().waiting.is_empty()
    }

    /// The trainer's control point is back. True once if manual ERG should be put back on.
    pub fn take_resume_manual_erg(&self) -> bool {
        std::mem::take(&mut self.state.lock().unwrap().resume_manual_erg)
    }

    /// The workout ended: nothing is waited for any more, and ERG doesn't come back on.
    pub fn workout_stopped(&self) {
        let mut s = self.state.lock().unwrap();
        s.waiting.clear();
        s.resume_manual_erg = false;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_a_drop_mid_workout_is_waited_for() {
        let links = LinkSupervisor::new();
        assert!(!links.link_lost("a".into(), false, true, 0.0), "the athlete disconnected it");
        assert!(!links.link_lost("a".into(), true, false, 0.0), "no workout to keep going");
        assert!(links.workout_should_end(0));
        assert!(links.link_lost("a".into(), true, true, 10.0));
        assert!(links.is_waiting("a".into()));
        assert!(!links.workout_should_end(0), "still waiting for it");
        assert_eq!(links.link_up("a".into(), 25.0), Some(15.0));
        assert_eq!(links.link_up("a".into(), 30.0), None, "not waited for any more");
    }

    #[test]
    fn retries_until_the_wait_runs_out() {
        let links = LinkSupervisor::new();
        assert_eq!(links.connect_failed("a".into(), 0.0), None, "an ordinary connect that failed");
        links.link_lost("a".into(), true, true, 100.0);
        // Dropping again while waiting keeps the first deadline.
        links.link_lost("a".into(), true, true, 200.0);
        assert_eq!(links.connect_failed("a".into(), 150.0), Some(RETRY_SECONDS));
        assert!(links.expired(399.0).is_empty());
        assert_eq!(links.expired(400.0), vec!["a".to_string()]);
        assert!(links.workout_should_end(0));
        links.link_lost("b".into(), true, true, 0.0);
        assert_eq!(links.connect_failed("b".into(), GIVE_UP_SECONDS), None, "gave up");
        assert!(!links.is_waiting("b".into()));
    }

    #[test]
    fn cancel_and_stop_end_the_wait() {
        let links = LinkSupervisor::new();
        links.link_lost("a".into(), true, true, 0.0);
        links.cancel("a".into());
        assert!(!links.is_waiting("a".into()));
        links.link_lost("b".into(), true, true, 0.0);
        links.workout_stopped();
        assert!(links.workout_should_end(0));
    }

    #[test]
    fn manual_erg_comes_back_once_after_a_drop() {
        let links = LinkSupervisor::new();
        links.trainer_lost(true, true, true, true);
        assert!(!links.take_resume_manual_erg(), "a plan writes its own target");
        links.trainer_lost(false, true, true, false);
        assert!(!links.take_resume_manual_erg(), "disconnected by hand");
        links.trainer_lost(true, true, true, false);
        assert!(links.take_resume_manual_erg());
        assert!(!links.take_resume_manual_erg(), "only once");
        links.trainer_lost(true, true, true, false);
        links.workout_stopped();
        assert!(!links.take_resume_manual_erg());
    }
}
