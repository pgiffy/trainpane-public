//! Log forwarding. The core never writes files itself: each app registers a `LogSink`, and
//! every `log::` macro in the crate (plus any panic) is handed to it. On macOS the sink is
//! the session log file, so core events land in order with the app's own.

use std::collections::HashMap;
use std::sync::{Arc, Mutex, Once, RwLock};
use std::time::{Duration, Instant};

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, uniffi::Enum)]
pub enum LogLevel {
    Error,
    Warn,
    Info,
    Debug,
    Trace,
}

impl LogLevel {
    fn filter(self) -> log::LevelFilter {
        match self {
            LogLevel::Error => log::LevelFilter::Error,
            LogLevel::Warn => log::LevelFilter::Warn,
            LogLevel::Info => log::LevelFilter::Info,
            LogLevel::Debug => log::LevelFilter::Debug,
            LogLevel::Trace => log::LevelFilter::Trace,
        }
    }
}

impl From<log::Level> for LogLevel {
    fn from(level: log::Level) -> Self {
        match level {
            log::Level::Error => LogLevel::Error,
            log::Level::Warn => LogLevel::Warn,
            log::Level::Info => LogLevel::Info,
            log::Level::Debug => LogLevel::Debug,
            log::Level::Trace => LogLevel::Trace,
        }
    }
}

/// Implemented by the app. Called on whichever thread called into the core, so an
/// implementation must be safe to call from any thread.
#[uniffi::export(with_foreign)]
pub trait LogSink: Send + Sync {
    fn log(&self, level: LogLevel, target: String, message: String);
}

static SINK: RwLock<Option<Arc<dyn LogSink>>> = RwLock::new(None);
static INSTALL: Once = Once::new();

struct Forwarder;

impl log::Log for Forwarder {
    fn enabled(&self, _: &log::Metadata) -> bool {
        true // `log::set_max_level` does the filtering.
    }

    fn log(&self, record: &log::Record) {
        // Clone the sink out of the lock so a slow sink never blocks a replacement.
        let sink = SINK.read().ok().and_then(|guard| guard.clone());
        if let Some(sink) = sink {
            let target = record.target();
            let target = target.strip_prefix("trainpane::").unwrap_or(target);
            sink.log(record.level().into(), target.to_string(), record.args().to_string());
        }
    }

    fn flush(&self) {}
}

static FORWARDER: Forwarder = Forwarder;

/// Routes core logging to `sink`, dropping anything below `max_level`. Safe to call again
/// to swap the sink or change the level.
#[uniffi::export]
pub fn set_log_sink(sink: Arc<dyn LogSink>, max_level: LogLevel) {
    if let Ok(mut slot) = SINK.write() {
        *slot = Some(sink);
    }
    INSTALL.call_once(|| {
        let _ = log::set_logger(&FORWARDER);
        // A panic aborts the app (UniFFI turns it into a fatal error on the Swift side) and
        // its message would otherwise go to a stderr nobody sees. Log it first; the
        // previous hook still runs, so crash reports are unchanged.
        let previous = std::panic::take_hook();
        std::panic::set_hook(Box::new(move |info| {
            log::error!(target: "panic", "{info}");
            previous(info);
        }));
    });
    log::set_max_level(max_level.filter());
}

/// How often a repeating warning is let through. A device that sends a malformed packet
/// at 4 Hz would otherwise bury the rest of the session.
const THROTTLE_WINDOW: Duration = Duration::from_secs(10);

/// Lets the first occurrence of each key through, then at most one per window, counting
/// what it held back in between.
#[derive(Default)]
pub(crate) struct Throttle {
    seen: HashMap<&'static str, (Instant, u32)>,
}

impl Throttle {
    /// `Some(suppressed)` when this occurrence should be logged.
    pub(crate) fn admit(&mut self, key: &'static str, now: Instant) -> Option<u32> {
        match self.seen.get_mut(key) {
            Some((last, suppressed)) if now.duration_since(*last) < THROTTLE_WINDOW => {
                *suppressed += 1;
                None
            }
            Some(entry) => {
                let held = entry.1;
                *entry = (now, 0);
                Some(held)
            }
            None => {
                self.seen.insert(key, (now, 0));
                Some(0)
            }
        }
    }
}

static THROTTLE: Mutex<Option<Throttle>> = Mutex::new(None);

/// Warns at most once per window for `key`. `message` is only built when it is logged.
/// `target` is the caller's `module_path!()`, so the line is attributed to the caller
/// rather than to this module.
pub(crate) fn warn_throttled(target: &str, key: &'static str, message: impl FnOnce() -> String) {
    let admitted = THROTTLE
        .lock()
        .ok()
        .and_then(|mut guard| guard.get_or_insert_with(Throttle::default).admit(key, Instant::now()));
    match admitted {
        Some(0) => log::warn!(target: target, "{}", message()),
        Some(held) => log::warn!(target: target, "{} ({held} similar suppressed)", message()),
        None => {}
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn throttle_admits_first_then_one_per_window() {
        let mut throttle = Throttle::default();
        let start = Instant::now();
        assert_eq!(throttle.admit("a", start), Some(0));
        assert_eq!(throttle.admit("a", start + Duration::from_secs(1)), None);
        assert_eq!(throttle.admit("a", start + Duration::from_secs(2)), None);
        // Other keys are independent.
        assert_eq!(throttle.admit("b", start + Duration::from_secs(2)), Some(0));
        assert_eq!(throttle.admit("a", start + THROTTLE_WINDOW), Some(2), "reports what it held back");
        assert_eq!(throttle.admit("a", start + THROTTLE_WINDOW + Duration::from_secs(1)), None);
    }

    struct Capture(Mutex<Vec<(LogLevel, String, String)>>);

    impl LogSink for Capture {
        fn log(&self, level: LogLevel, target: String, message: String) {
            self.0.lock().unwrap().push((level, target, message));
        }
    }

    #[test]
    fn forwards_core_logging_to_the_sink() {
        let capture = Arc::new(Capture(Mutex::new(Vec::new())));
        set_log_sink(capture.clone(), LogLevel::Info);
        // A malformed packet is the case the app most needs a record of.
        assert!(crate::decode::decode_heart_rate(vec![]).is_err());
        log::debug!("below the level, dropped");
        // Copied out, not held: a failing assert panics, and the panic hook logs through
        // this same sink.
        let lines = capture.0.lock().unwrap().clone();
        let rejected = lines.iter().find(|(_, target, _)| target == "decode").expect("decode warning forwarded");
        assert_eq!(rejected.0, LogLevel::Warn);
        assert!(rejected.2.contains("heart rate"), "names the packet: {}", rejected.2);
        assert!(!lines.iter().any(|(_, _, m)| m.contains("dropped")));
    }
}
