//! Equipment reports (`docs/hardware-and-usage-data.md`, part 1): what each connected
//! device is, what a workout used it for and how well it held up, kept as the apps see
//! Bluetooth events. When a workout ends the athlete can mark each device as worked or
//! not; [`EquipmentLog::report_json`] turns that into the body the API stores, the same
//! for every app.
//!
//! A report carries no workout data: no samples, location, heart rate or power values.

use std::collections::BTreeMap;
use std::sync::Mutex;

use serde::Serialize;

use crate::recording::WorkoutMode;

/// What a workout used a device for.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Serialize, uniffi::Enum)]
#[serde(rename_all = "camelCase")]
pub enum EquipmentRole {
    Power,
    Cadence,
    /// Treadmill belt speed.
    Speed,
    Incline,
    /// The machine's own distance total.
    Distance,
    HeartRate,
    /// Pace and distance from a running footpod.
    Footpod,
    /// The trainer held a target power.
    Erg,
    /// The trainer followed virtual gears (simulation mode).
    Gearing,
    /// Handlebar controls (Zwift Ride).
    Controls,
}

/// The Device Information service's characteristics the app reads. The serial number
/// (`2A25`) is deliberately not among them.
#[derive(Debug, Clone, Copy, PartialEq, Eq, uniffi::Enum)]
pub enum DeviceInfoField {
    /// `2A29`
    Manufacturer,
    /// `2A24`
    Model,
    /// `2A26`
    Firmware,
    /// `2A27`
    Hardware,
    /// `2A28`
    Software,
}

/// A device as the push popover and the Devices list show it.
#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct EquipmentDevice {
    /// The app's own identifier for the peripheral; never sent.
    pub id: String,
    /// The advertised name with any serial-like suffix removed.
    pub name: String,
    pub manufacturer: Option<String>,
    pub model: Option<String>,
    pub firmware: Option<String>,
    pub hardware: Option<String>,
    pub software: Option<String>,
    /// Roles in the current or last workout, in a fixed order.
    pub roles: Vec<EquipmentRole>,
}

/// The athlete's word on one device.
#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct EquipmentVerdict {
    pub id: String,
    /// `None` when left blank.
    pub worked: Option<bool>,
    pub note: String,
}

/// What the report says about the app and computer it came from.
#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct EquipmentContext {
    pub app_version: String,
    /// e.g. `macOS 15.3`, `Windows 10.0.22631`.
    pub os: String,
    /// The Bluetooth adapter, where the platform says (Windows).
    pub bluetooth_adapter: Option<String>,
}

const MAX_NOTE_CHARS: usize = 200;
const MAX_FIELD_CHARS: usize = 64;

#[derive(Debug, Default)]
struct Device {
    name: String,
    manufacturer: Option<String>,
    model: Option<String>,
    firmware: Option<String>,
    hardware: Option<String>,
    software: Option<String>,
    services: Vec<String>,
    /// While connected: when the link came up.
    connected_since: Option<f64>,
    /// When the app last asked to connect, for the connect time.
    connect_started: Option<f64>,
    /// From asking to connect to the first reading, for the link that's up.
    connect_ms: Option<u32>,
    connect_failures: u32,
    // This workout:
    roles: Vec<EquipmentRole>,
    seconds_connected: f64,
    drops: u32,
    last_reading: Option<f64>,
    longest_gap: f64,
    controls_sent: u32,
    first_control_sent: Option<f64>,
    first_control_ms: Option<u32>,
    controls_accepted: u32,
    controls_refused: u32,
}

impl Device {
    fn used(&self) -> bool {
        !self.roles.is_empty()
    }

    fn view(&self, id: &str) -> EquipmentDevice {
        EquipmentDevice {
            id: id.to_string(),
            name: self.name.clone(),
            manufacturer: self.manufacturer.clone(),
            model: self.model.clone(),
            firmware: self.firmware.clone(),
            hardware: self.hardware.clone(),
            software: self.software.clone(),
            roles: self.roles.clone(),
        }
    }
}

#[derive(Debug, Default)]
struct Log {
    devices: BTreeMap<String, Device>,
    workout_id: Option<String>,
    mode: Option<WorkoutMode>,
    started: Option<f64>,
    /// Set when the workout ends; readings after it no longer count.
    ended: Option<f64>,
}

impl Log {
    fn in_workout(&self, now: f64) -> bool {
        self.started.is_some_and(|start| now >= start) && self.ended.is_none()
    }

    /// Folds the open connected stretch into the workout's total, up to `now`.
    fn settle(&mut self, id: &str, now: f64) {
        let Some(start) = self.started else { return };
        let end = self.ended.unwrap_or(now).min(now);
        if let Some(device) = self.devices.get_mut(id) {
            if let Some(since) = device.connected_since {
                let from = since.max(start);
                if end > from {
                    device.seconds_connected += end - from;
                }
                device.connected_since = Some(end.max(since));
            }
        }
    }
}

/// Every device the app has seen this session, and what the current (or last) workout
/// did with each.
#[derive(Debug, Default, uniffi::Object)]
pub struct EquipmentLog {
    log: Mutex<Log>,
}

#[uniffi::export]
impl EquipmentLog {
    #[uniffi::constructor]
    pub fn new() -> Self {
        Self::default()
    }

    /// The app asked to connect.
    pub fn connecting(&self, id: String, name: Option<String>, now: f64) {
        let mut log = self.log.lock().unwrap();
        let device = log.devices.entry(id).or_default();
        if let Some(name) = name {
            device.name = public_name(&name);
        }
        device.connect_started = Some(now);
        device.connect_ms = None;
    }

    pub fn connect_failed(&self, id: String) {
        let mut log = self.log.lock().unwrap();
        log.devices.entry(id).or_default().connect_failures += 1;
    }

    /// The link is up.
    pub fn connected(&self, id: String, name: Option<String>, now: f64) {
        let mut log = self.log.lock().unwrap();
        let device = log.devices.entry(id).or_default();
        if let Some(name) = name {
            device.name = public_name(&name);
        }
        device.connected_since = Some(now);
    }

    /// The link went down: `dropped` when the device or the radio ended it, not the
    /// athlete or the app.
    pub fn disconnected(&self, id: String, dropped: bool, now: f64) {
        let mut log = self.log.lock().unwrap();
        log.settle(&id, now);
        let in_workout = log.in_workout(now);
        if let Some(device) = log.devices.get_mut(&id) {
            device.connected_since = None;
            device.last_reading = None;
            if dropped && in_workout {
                device.drops += 1;
            }
        }
    }

    /// The services discovery found, as UUID strings.
    pub fn services(&self, id: String, uuids: Vec<String>) {
        let mut log = self.log.lock().unwrap();
        let device = log.devices.entry(id).or_default();
        for uuid in uuids {
            if let Some(name) = service_name(&uuid) {
                if !device.services.iter().any(|s| s == name) {
                    device.services.push(name.to_string());
                }
            }
        }
    }

    /// One Device Information value, as the device sent it (UTF-8).
    pub fn device_info(&self, id: String, field: DeviceInfoField, value: Vec<u8>) {
        let text = clean(&String::from_utf8_lossy(&value), MAX_FIELD_CHARS);
        if text.is_empty() {
            return;
        }
        let mut log = self.log.lock().unwrap();
        let device = log.devices.entry(id).or_default();
        let slot = match field {
            DeviceInfoField::Manufacturer => &mut device.manufacturer,
            DeviceInfoField::Model => &mut device.model,
            DeviceInfoField::Firmware => &mut device.firmware,
            DeviceInfoField::Hardware => &mut device.hardware,
            DeviceInfoField::Software => &mut device.software,
        };
        *slot = Some(text);
    }

    /// A reading the app used from this device.
    pub fn reading(&self, id: String, role: EquipmentRole, now: f64) {
        let mut log = self.log.lock().unwrap();
        let in_workout = log.in_workout(now);
        let device = log.devices.entry(id).or_default();
        if device.connect_ms.is_none() {
            if let Some(start) = device.connect_started {
                device.connect_ms = Some(millis(now - start));
            }
        }
        if !in_workout {
            return;
        }
        add_role(device, role);
        if let Some(last) = device.last_reading {
            device.longest_gap = device.longest_gap.max(now - last);
        }
        device.last_reading = Some(now);
    }

    /// A control-point write the workout made (a target power or a simulation grade):
    /// `role` is [`EquipmentRole::Erg`] or [`EquipmentRole::Gearing`].
    pub fn control_sent(&self, id: String, role: EquipmentRole, now: f64) {
        let mut log = self.log.lock().unwrap();
        if !log.in_workout(now) {
            return;
        }
        let device = log.devices.entry(id).or_default();
        add_role(device, role);
        device.controls_sent += 1;
        device.first_control_sent.get_or_insert(now);
    }

    /// The trainer's answer to a control-point write.
    pub fn control_response(&self, id: String, accepted: bool, now: f64) {
        let mut log = self.log.lock().unwrap();
        if !log.in_workout(now) {
            return;
        }
        let device = log.devices.entry(id).or_default();
        if accepted {
            device.controls_accepted += 1;
            if device.first_control_ms.is_none() {
                if let Some(sent) = device.first_control_sent {
                    device.first_control_ms = Some(millis(now - sent));
                }
            }
        } else {
            device.controls_refused += 1;
        }
    }

    /// A workout started: its counters start from zero.
    pub fn start_workout(&self, workout_id: String, mode: WorkoutMode, now: f64) {
        let mut log = self.log.lock().unwrap();
        log.workout_id = Some(workout_id);
        log.mode = Some(mode);
        log.started = Some(now);
        log.ended = None;
        for device in log.devices.values_mut() {
            device.roles.clear();
            device.seconds_connected = 0.0;
            device.drops = 0;
            device.last_reading = None;
            device.longest_gap = 0.0;
            device.controls_sent = 0;
            device.first_control_sent = None;
            device.first_control_ms = None;
            device.controls_accepted = 0;
            device.controls_refused = 0;
            if device.connected_since.is_some() {
                device.connected_since = Some(now);
            }
        }
    }

    pub fn end_workout(&self, now: f64) {
        let mut log = self.log.lock().unwrap();
        if log.started.is_none() || log.ended.is_some() {
            return;
        }
        let ids: Vec<String> = log.devices.keys().cloned().collect();
        for id in &ids {
            log.settle(id, now);
        }
        log.ended = Some(now);
    }

    /// The devices the current or last workout used, by name.
    pub fn workout_devices(&self) -> Vec<EquipmentDevice> {
        let log = self.log.lock().unwrap();
        let mut used: Vec<EquipmentDevice> = log.devices.iter().filter(|(_, d)| d.used()).map(|(id, d)| d.view(id)).collect();
        used.sort_by(|a, b| a.name.cmp(&b.name));
        used
    }

    /// What is known about one device, for the Devices list.
    pub fn device(&self, id: String) -> Option<EquipmentDevice> {
        let log = self.log.lock().unwrap();
        log.devices.get(&id).map(|d| d.view(&id))
    }

    /// The report body for `POST /api/device-reports`, or `None` when the last workout
    /// used no device. Verdicts for devices the workout didn't use are ignored.
    pub fn report_json(&self, verdicts: Vec<EquipmentVerdict>, context: EquipmentContext) -> Option<String> {
        let log = self.log.lock().unwrap();
        let (Some(workout_id), Some(mode), Some(started)) = (log.workout_id.clone(), log.mode, log.started) else {
            return None;
        };
        let ended = log.ended?;
        let devices: Vec<ReportDevice> = log
            .devices
            .iter()
            .filter(|(_, d)| d.used())
            .map(|(id, d)| {
                let verdict = verdicts.iter().find(|v| &v.id == id);
                ReportDevice {
                    name: d.name.clone(),
                    manufacturer: d.manufacturer.clone(),
                    model: d.model.clone(),
                    firmware: d.firmware.clone(),
                    hardware: d.hardware.clone(),
                    software: d.software.clone(),
                    services: d.services.clone(),
                    roles: d.roles.clone(),
                    seconds_connected: d.seconds_connected.round() as u32,
                    drops: d.drops,
                    longest_gap_seconds: (d.longest_gap * 10.0).round() / 10.0,
                    connect_ms: d.connect_ms,
                    connect_failures: d.connect_failures,
                    controls: (d.controls_sent > 0).then_some(ReportControls {
                        sent: d.controls_sent,
                        accepted: d.controls_accepted,
                        refused: d.controls_refused,
                        first_response_ms: d.first_control_ms,
                    }),
                    worked: verdict.and_then(|v| v.worked),
                    note: verdict.map(|v| clean(&v.note, MAX_NOTE_CHARS)).unwrap_or_default(),
                }
            })
            .collect();
        if devices.is_empty() {
            return None;
        }
        let report = Report {
            workout_id,
            workout_kind: match mode {
                WorkoutMode::Running => "run",
                WorkoutMode::Biking => "ride",
                WorkoutMode::MockSwim => "swim",
            },
            workout_seconds: (ended - started).max(0.0).round() as u32,
            app_version: clean(&context.app_version, MAX_FIELD_CHARS),
            os: clean(&context.os, MAX_FIELD_CHARS),
            bluetooth_adapter: context.bluetooth_adapter.map(|a| clean(&a, MAX_FIELD_CHARS)).filter(|a| !a.is_empty()),
            devices,
        };
        serde_json::to_string(&report).ok()
    }
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct Report {
    workout_id: String,
    workout_kind: &'static str,
    workout_seconds: u32,
    app_version: String,
    os: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    bluetooth_adapter: Option<String>,
    devices: Vec<ReportDevice>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ReportDevice {
    name: String,
    manufacturer: Option<String>,
    model: Option<String>,
    firmware: Option<String>,
    hardware: Option<String>,
    software: Option<String>,
    services: Vec<String>,
    roles: Vec<EquipmentRole>,
    seconds_connected: u32,
    drops: u32,
    longest_gap_seconds: f64,
    connect_ms: Option<u32>,
    connect_failures: u32,
    controls: Option<ReportControls>,
    worked: Option<bool>,
    note: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ReportControls {
    sent: u32,
    accepted: u32,
    refused: u32,
    first_response_ms: Option<u32>,
}

fn add_role(device: &mut Device, role: EquipmentRole) {
    if let Err(at) = device.roles.binary_search(&role) {
        device.roles.insert(at, role);
    }
}

fn millis(seconds: f64) -> u32 {
    (seconds.max(0.0) * 1000.0).round().min(u32::MAX as f64) as u32
}

/// Printable text only, trimmed and capped.
fn clean(text: &str, max: usize) -> String {
    text.chars()
        .filter(|c| !c.is_control())
        .collect::<String>()
        .trim()
        .chars()
        .take(max)
        .collect::<String>()
        .trim()
        .to_string()
}

/// The advertised name without what tells one unit from another: a last word with a
/// digit in it that looks like a serial or unit suffix (`KICKR CORE 1A2B` → `KICKR CORE`).
#[uniffi::export]
pub fn equipment_public_name(name: String) -> String {
    public_name(&name)
}

fn public_name(name: &str) -> String {
    let name = clean(name, MAX_FIELD_CHARS);
    let words: Vec<&str> = name.split_whitespace().collect();
    if words.len() > 1 {
        let last = words[words.len() - 1];
        let serial_like = last.len() >= 3
            && last.chars().any(|c| c.is_ascii_digit())
            && last.chars().all(|c| c.is_ascii_alphanumeric() || c == '-' || c == ':' || c == '_');
        if serial_like {
            return words[..words.len() - 1].join(" ");
        }
    }
    name
}

fn service_name(uuid: &str) -> Option<&'static str> {
    let upper = uuid.trim().to_uppercase();
    let short = upper
        .strip_suffix("-0000-1000-8000-00805F9B34FB")
        .and_then(|head| head.strip_prefix("0000"))
        .unwrap_or(&upper);
    Some(match short {
        "1826" => "FTMS",
        "1818" => "Cycling Power",
        "1816" => "Cycling Speed and Cadence",
        "180D" => "Heart Rate",
        "1814" => "Running Speed and Cadence",
        "180A" => "Device Information",
        "FC82" | "00000001-19CA-4651-86E5-FA29DCDD09D1" => "Zwift controls",
        _ => return None,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn context() -> EquipmentContext {
        EquipmentContext { app_version: "0.3.9".into(), os: "macOS 15.3".into(), bluetooth_adapter: None }
    }

    fn report(log: &EquipmentLog, verdicts: Vec<EquipmentVerdict>) -> serde_json::Value {
        serde_json::from_str(&log.report_json(verdicts, context()).expect("a report")).unwrap()
    }

    #[test]
    fn names_lose_their_serial_suffix() {
        assert_eq!(public_name("KICKR CORE 1A2B"), "KICKR CORE");
        assert_eq!(public_name("HRM-Pro 1234"), "HRM-Pro");
        assert_eq!(public_name("Tacx Flux 2 1234"), "Tacx Flux 2");
        assert_eq!(public_name("Stryd"), "Stryd");
        assert_eq!(public_name("COROS HEART RATE"), "COROS HEART RATE");
        assert_eq!(public_name("  Zwift Ride  "), "Zwift Ride");
        assert_eq!(public_name("KICKR RUN"), "KICKR RUN");
    }

    #[test]
    fn a_workout_reports_roles_drops_gaps_and_control() {
        let log = EquipmentLog::new();
        log.connecting("t".into(), Some("KICKR CORE 1A2B".into()), 0.0);
        log.connected("t".into(), Some("KICKR CORE 1A2B".into()), 0.5);
        log.services("t".into(), vec!["1826".into(), "0000180A-0000-1000-8000-00805F9B34FB".into(), "180F".into()]);
        log.device_info("t".into(), DeviceInfoField::Manufacturer, b"Wahoo Fitness\0".to_vec());
        log.device_info("t".into(), DeviceInfoField::Firmware, b"4.2.1".to_vec());
        log.reading("t".into(), EquipmentRole::Power, 1.0);
        // An idle strap that sent nothing during the workout isn't in the report.
        log.connected("h".into(), Some("HRM 99".into()), 1.0);

        log.start_workout("w-1".into(), WorkoutMode::Biking, 10.0);
        log.reading("t".into(), EquipmentRole::Power, 11.0);
        log.reading("t".into(), EquipmentRole::Cadence, 12.0);
        log.reading("t".into(), EquipmentRole::Power, 16.0);
        log.control_sent("t".into(), EquipmentRole::Erg, 20.0);
        log.control_response("t".into(), true, 20.25);
        log.control_response("t".into(), false, 21.0);
        log.disconnected("t".into(), true, 30.0);
        log.connected("t".into(), None, 40.0);
        log.reading("t".into(), EquipmentRole::Power, 41.0);
        log.end_workout(70.0);

        let devices = log.workout_devices();
        assert_eq!(devices.len(), 1);
        assert_eq!(devices[0].name, "KICKR CORE");
        assert_eq!(devices[0].roles, vec![EquipmentRole::Power, EquipmentRole::Cadence, EquipmentRole::Erg]);

        let r = report(&log, vec![EquipmentVerdict { id: "t".into(), worked: Some(true), note: "fine\n".into() }]);
        assert_eq!(r["workoutId"], "w-1");
        assert_eq!(r["workoutKind"], "ride");
        assert_eq!(r["workoutSeconds"], 60);
        let d = &r["devices"][0];
        assert_eq!(d["name"], "KICKR CORE");
        assert_eq!(d["manufacturer"], "Wahoo Fitness");
        assert_eq!(d["firmware"], "4.2.1");
        assert_eq!(d["services"], serde_json::json!(["FTMS", "Device Information"]));
        assert_eq!(d["roles"], serde_json::json!(["power", "cadence", "erg"]));
        assert_eq!(d["drops"], 1);
        assert_eq!(d["secondsConnected"], 50, "10–30 and 40–70");
        assert_eq!(d["longestGapSeconds"], 4.0, "the gap across the drop doesn't count");
        assert_eq!(d["connectMs"], 1000);
        assert_eq!(d["controls"], serde_json::json!({"sent": 1, "accepted": 1, "refused": 1, "firstResponseMs": 250}));
        assert_eq!(d["worked"], true);
        assert_eq!(d["note"], "fine");
        assert_eq!(r["devices"].as_array().unwrap().len(), 1);
    }

    #[test]
    fn nothing_to_report_without_a_finished_workout_that_used_a_device() {
        let log = EquipmentLog::new();
        assert!(log.report_json(vec![], context()).is_none());
        log.connected("h".into(), Some("HRM".into()), 0.0);
        log.start_workout("w".into(), WorkoutMode::MockSwim, 1.0);
        log.reading("h".into(), EquipmentRole::HeartRate, 2.0);
        assert!(log.report_json(vec![], context()).is_none(), "still running");
        log.end_workout(3.0);
        assert!(log.reading_after_end_is_ignored());
        let r = report(&log, vec![]);
        assert_eq!(r["devices"][0]["worked"], serde_json::Value::Null);
        assert_eq!(r["devices"][0]["controls"], serde_json::Value::Null);
    }

    #[test]
    fn a_new_workout_starts_counting_again() {
        let log = EquipmentLog::new();
        log.connected("t".into(), Some("Trainer".into()), 0.0);
        log.start_workout("a".into(), WorkoutMode::Biking, 0.0);
        log.reading("t".into(), EquipmentRole::Power, 1.0);
        log.disconnected("t".into(), true, 2.0);
        log.end_workout(3.0);
        log.connected("t".into(), None, 4.0);
        log.start_workout("b".into(), WorkoutMode::Running, 5.0);
        assert!(log.workout_devices().is_empty());
        log.reading("t".into(), EquipmentRole::Speed, 6.0);
        log.end_workout(9.0);
        let r = report(&log, vec![]);
        assert_eq!(r["workoutId"], "b");
        assert_eq!(r["devices"][0]["drops"], 0);
        assert_eq!(r["devices"][0]["roles"], serde_json::json!(["speed"]));
        assert_eq!(r["devices"][0]["secondsConnected"], 4);
    }

    impl EquipmentLog {
        fn reading_after_end_is_ignored(&self) -> bool {
            self.reading("h".into(), EquipmentRole::Power, 4.0);
            self.workout_devices()[0].roles == vec![EquipmentRole::HeartRate]
        }
    }
}
