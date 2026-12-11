//! Bluetooth SIG packet decoding and FTMS control-point commands. Telemetry is read-only;
//! the control point is the one thing the app writes, and only to hold a bike trainer in ERG.

use crate::logging::warn_throttled;

#[derive(Debug, Clone, PartialEq, thiserror::Error, uniffi::Error)]
pub enum DecodeError {
    /// The flags promised a field the packet is too short to hold.
    #[error("{field} needs {needed} bytes but the packet has {len}")]
    Truncated { field: String, needed: u32, len: u32 },
}

/// Bounds-checked little-endian reads that name the field they were reading when the
/// packet runs out, so a rejected packet says why.
struct Reader<'a>(&'a [u8]);

impl Reader<'_> {
    fn bytes<const N: usize>(&self, at: usize, field: &str) -> Result<[u8; N], DecodeError> {
        self.0
            .get(at..at + N)
            .map(|slice| slice.try_into().expect("slice length is N"))
            .ok_or_else(|| DecodeError::Truncated {
                field: field.to_string(),
                needed: (at + N) as u32,
                len: self.0.len() as u32,
            })
    }

    fn u8(&self, at: usize, field: &str) -> Result<u8, DecodeError> {
        Ok(self.bytes::<1>(at, field)?[0])
    }

    fn u16(&self, at: usize, field: &str) -> Result<u16, DecodeError> {
        Ok(u16::from_le_bytes(self.bytes(at, field)?))
    }

    fn i16(&self, at: usize, field: &str) -> Result<i16, DecodeError> {
        Ok(i16::from_le_bytes(self.bytes(at, field)?))
    }

    fn u24(&self, at: usize, field: &str) -> Result<u32, DecodeError> {
        let [a, b, c] = self.bytes(at, field)?;
        Ok(u32::from_le_bytes([a, b, c, 0]))
    }

    fn u32(&self, at: usize, field: &str) -> Result<u32, DecodeError> {
        Ok(u32::from_le_bytes(self.bytes(at, field)?))
    }
}

fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|b| format!("{b:02X}")).collect::<Vec<_>>().join(" ")
}

/// Logs a rejected packet with its bytes — enough to turn it into a unit test here.
fn reported<T>(key: &'static str, what: &str, bytes: &[u8], result: Result<T, DecodeError>) -> Result<T, DecodeError> {
    if let Err(error) = &result {
        warn_throttled(module_path!(), key, || format!("Rejected {what} packet [{}]: {error}", hex(bytes)));
    }
    result
}

/// FTMS Treadmill Data. A field is `None` when the packet's flags leave it out.
#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct TreadmillData {
    pub flags: u16,
    pub speed_mps: Option<f64>,
    pub distance_meters: Option<f64>,
    pub incline_percent: Option<f64>,
    pub heart_rate_bpm: Option<f64>,
    pub power_watts: Option<f64>,
}

/// FTMS Indoor Bike Data: smart trainers and spin bikes (Schwinn IC4, Bowflex C6 and
/// others) that send power and cadence only this way. `None` when the flags leave it out.
#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct IndoorBikeData {
    pub flags: u16,
    pub speed_mps: Option<f64>,
    pub cadence_rpm: Option<f64>,
    pub distance_meters: Option<f64>,
    pub power_watts: Option<f64>,
    pub heart_rate_bpm: Option<f64>,
}

/// Running Speed and Cadence Measurement: footpods such as Stryd and the Zwift RunPod.
#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct RunningSpeedCadence {
    pub flags: u8,
    pub speed_mps: f64,
    /// Steps per minute.
    pub cadence_spm: f64,
    /// Since the pod woke up, when it sends it.
    pub distance_meters: Option<f64>,
}

#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct CyclingPower {
    pub flags: u16,
    pub power_watts: f64,
}

#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct CadenceData {
    pub flags: u8,
    pub cadence_rpm: Option<f64>,
}

#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct HeartRate {
    pub flags: u8,
    pub bpm: f64,
}

/// Bluetooth SIG Fitness Machine Service, Treadmill Data (0x2ACD).
#[uniffi::export]
pub fn decode_treadmill_data(bytes: Vec<u8>) -> Result<TreadmillData, DecodeError> {
    reported("decode.treadmill", "treadmill data", &bytes, treadmill(&bytes))
}

/// Bluetooth SIG Fitness Machine Service, Indoor Bike Data (0x2AD2).
#[uniffi::export]
pub fn decode_indoor_bike_data(bytes: Vec<u8>) -> Result<IndoorBikeData, DecodeError> {
    reported("decode.indoor_bike", "indoor bike data", &bytes, indoor_bike(&bytes))
}

/// Bluetooth SIG Running Speed and Cadence Service (0x1814), RSC Measurement (0x2A53).
#[uniffi::export]
pub fn decode_running_speed_cadence(bytes: Vec<u8>) -> Result<RunningSpeedCadence, DecodeError> {
    reported("decode.running", "running speed and cadence", &bytes, running(&bytes))
}

/// Bluetooth SIG Cycling Power Service (0x1818), Cycling Power Measurement (0x2A63).
#[uniffi::export]
pub fn decode_cycling_power(bytes: Vec<u8>) -> Result<CyclingPower, DecodeError> {
    reported("decode.power", "cycling power", &bytes, cycling_power(&bytes))
}

/// Bluetooth SIG CSC Service (0x1816), CSC Measurement (0x2A5B).
#[uniffi::export]
pub fn decode_cycling_cadence(bytes: Vec<u8>) -> Result<CadenceData, DecodeError> {
    reported("decode.cadence", "cadence", &bytes, cadence(&bytes))
}

/// Bluetooth SIG Heart Rate Service (0x180D), Heart Rate Measurement (0x2A37).
#[uniffi::export]
pub fn decode_heart_rate(bytes: Vec<u8>) -> Result<HeartRate, DecodeError> {
    reported("decode.heart_rate", "heart rate", &bytes, heart_rate(&bytes))
}

fn treadmill(b: &[u8]) -> Result<TreadmillData, DecodeError> {
    let r = Reader(b);
    let flags = r.u16(0, "flags")?;
    let has = |bit: u16| flags & (1 << bit) != 0;
    let mut i = 2;
    let mut out = TreadmillData {
        flags,
        speed_mps: None,
        distance_meters: None,
        incline_percent: None,
        heart_rate_bpm: None,
        power_watts: None,
    };

    // FTMS bit 0 means "more data"; when set, instantaneous speed is absent.
    if !has(0) {
        // 0.01 km/h resolution.
        out.speed_mps = Some(f64::from(r.u16(i, "speed")?) / 100.0 / 3.6);
        i += 2;
    }
    if has(1) { r.u16(i, "average speed")?; i += 2; }
    if has(2) {
        out.distance_meters = Some(f64::from(r.u24(i, "total distance")?));
        i += 3;
    }
    if has(3) {
        out.incline_percent = Some(f64::from(r.i16(i, "inclination")?) / 10.0);
        i += 4; // Inclination followed by ramp angle.
    }
    if has(4) { i += 4; } // Positive and negative elevation gain.
    if has(5) { i += 1; } // Instantaneous pace.
    if has(6) { i += 1; } // Average pace.
    if has(7) { i += 5; } // Total energy, per hour, per minute.
    if has(8) {
        out.heart_rate_bpm = Some(f64::from(r.u8(i, "heart rate")?));
        i += 1;
    }
    if has(9) { i += 1; } // Metabolic equivalent.
    if has(10) { i += 2; } // Elapsed time.
    if has(11) { i += 2; } // Remaining time.
    if has(12) {
        i += 2; // Force on belt.
        out.power_watts = Some(f64::from(r.i16(i, "power output")?));
        i += 2;
    }
    if has(13) { r.i16(i, "average power")?; i += 2; }
    if has(14) { r.i16(i, "resistance level")?; }
    Ok(out)
}

fn indoor_bike(b: &[u8]) -> Result<IndoorBikeData, DecodeError> {
    let r = Reader(b);
    let flags = r.u16(0, "flags")?;
    let has = |bit: u16| flags & (1 << bit) != 0;
    let mut i = 2;
    let mut out = IndoorBikeData {
        flags,
        speed_mps: None,
        cadence_rpm: None,
        distance_meters: None,
        power_watts: None,
        heart_rate_bpm: None,
    };

    // As in Treadmill Data, bit 0 set ("more data") means speed is absent.
    if !has(0) {
        out.speed_mps = Some(f64::from(r.u16(i, "speed")?) / 100.0 / 3.6);
        i += 2;
    }
    if has(1) { r.u16(i, "average speed")?; i += 2; }
    if has(2) {
        // 0.5 rpm resolution.
        out.cadence_rpm = Some(f64::from(r.u16(i, "cadence")?) / 2.0);
        i += 2;
    }
    if has(3) { r.u16(i, "average cadence")?; i += 2; }
    if has(4) {
        out.distance_meters = Some(f64::from(r.u24(i, "total distance")?));
        i += 3;
    }
    if has(5) { r.i16(i, "resistance level")?; i += 2; }
    if has(6) {
        out.power_watts = Some(f64::from(r.i16(i, "power")?));
        i += 2;
    }
    if has(7) { r.i16(i, "average power")?; i += 2; }
    if has(8) { i += 5; } // Total energy, per hour, per minute.
    if has(9) {
        out.heart_rate_bpm = Some(f64::from(r.u8(i, "heart rate")?));
    }
    Ok(out)
}

fn running(b: &[u8]) -> Result<RunningSpeedCadence, DecodeError> {
    let r = Reader(b);
    let flags = r.u8(0, "flags")?;
    // 1/256 m/s resolution.
    let speed_mps = f64::from(r.u16(1, "speed")?) / 256.0;
    let cadence_spm = f64::from(r.u8(3, "cadence")?);
    let mut i = 4;
    if flags & 1 != 0 { r.u16(i, "stride length")?; i += 2; }
    // 1/10 m resolution.
    let distance_meters = if flags & 2 != 0 { Some(f64::from(r.u32(i, "total distance")?) / 10.0) } else { None };
    Ok(RunningSpeedCadence { flags, speed_mps, cadence_spm, distance_meters })
}

fn cycling_power(b: &[u8]) -> Result<CyclingPower, DecodeError> {
    let r = Reader(b);
    Ok(CyclingPower { flags: r.u16(0, "flags")?, power_watts: f64::from(r.i16(2, "instantaneous power")?) })
}

fn cadence(b: &[u8]) -> Result<CadenceData, DecodeError> {
    let r = Reader(b);
    let flags = r.u8(0, "flags")?;
    let mut i = 1;
    if flags & 1 != 0 { i += 6; } // Cumulative wheel revolutions + event time.
    let cadence_rpm = if flags & 2 != 0 {
        Some(f64::from(r.u16(i, "crank revolutions")?) / 1024.0 * 60.0)
    } else {
        None
    };
    Ok(CadenceData { flags, cadence_rpm })
}

fn heart_rate(b: &[u8]) -> Result<HeartRate, DecodeError> {
    let r = Reader(b);
    let flags = r.u8(0, "flags")?;
    // Bit 0 selects the Heart Rate value format: 0 = UINT8, 1 = UINT16.
    let bpm = if flags & 1 == 0 { f64::from(r.u8(1, "heart rate")?) } else { f64::from(r.u16(1, "heart rate")?) };
    // Bits 1–2 are sensor contact: bit 2 says the strap reports it, bit 1 that it has skin
    // contact. A strap taken off keeps sending its last reading, so that reads as 0.
    let contact_lost = flags & 0b110 == 0b100;
    Ok(HeartRate { flags, bpm: if contact_lost { 0.0 } else { bpm } })
}

// MARK: - Fitness Machine Control Point (0x2AD9)

/// Request Control (opcode 0x00): required before any target-setting command.
#[uniffi::export]
pub fn encode_request_control() -> Vec<u8> {
    vec![0x00]
}

/// Set Target Power (opcode 0x05): ERG target in watts, sint16 little-endian. Out-of-range
/// values clamp rather than wrap.
#[uniffi::export]
pub fn encode_set_target_power(watts: i32) -> Vec<u8> {
    let w = (watts.clamp(i16::MIN.into(), i16::MAX.into()) as i16).to_le_bytes();
    vec![0x05, w[0], w[1]]
}

/// Set Indoor Bike Simulation Parameters (opcode 0x11): still air, `grade_percent` (sint16,
/// 0.01 %), and fixed rolling resistance (Crr 0.004, uint8 in 0.0001) and wind resistance
/// (0.51 kg/m, uint8 in 0.01): the trainer leaves ERG and resists like a road.
#[uniffi::export]
pub fn encode_set_simulation(grade_percent: f64) -> Vec<u8> {
    let grade = ((grade_percent * 100.0).round().clamp(i16::MIN.into(), i16::MAX.into()) as i16).to_le_bytes();
    vec![0x11, 0x00, 0x00, grade[0], grade[1], 40, 51]
}

/// Stop or Pause (opcode 0x08, parameter 0x01 = Stop): leave ERG.
#[uniffi::export]
pub fn encode_stop() -> Vec<u8> {
    vec![0x08, 0x01]
}

/// FTMS result codes from a Control Point Response (opcode 0x80).
#[derive(Debug, Clone, Copy, PartialEq, Eq, uniffi::Enum)]
pub enum ControlResult {
    Success,
    NotSupported,
    InvalidParameter,
    OperationFailed,
    ControlNotPermitted,
    /// Any other code, or `0` when the indication is not a response at all.
    Unexpected { code: u8 },
}

#[uniffi::export]
pub fn decode_control_response(bytes: Vec<u8>) -> ControlResult {
    let code = if bytes.first() == Some(&0x80) { bytes.get(2).copied().unwrap_or(0) } else { 0 };
    let result = match code {
        1 => ControlResult::Success,
        2 => ControlResult::NotSupported,
        3 => ControlResult::InvalidParameter,
        4 => ControlResult::OperationFailed,
        5 => ControlResult::ControlNotPermitted,
        code => ControlResult::Unexpected { code },
    };
    log::debug!("Control point response [{}]: {result:?}", hex(&bytes));
    result
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn simulation_parameters_carry_the_grade() {
        assert_eq!(encode_set_simulation(0.0), vec![0x11, 0, 0, 0, 0, 40, 51]);
        assert_eq!(encode_set_simulation(5.25), vec![0x11, 0, 0, 0x0D, 0x02, 40, 51]);
        assert_eq!(encode_set_simulation(-1.0), vec![0x11, 0, 0, 0x9C, 0xFF, 40, 51]);
    }

    #[test]
    fn decodes_indoor_bike_speed_cadence_power() {
        // Flags 0x0044: speed, cadence (bit 2), power (bit 6). 32.00 km/h, 90 rpm, 215 W.
        let r = indoor_bike(&[0x44, 0x00, 0x80, 0x0C, 0xB4, 0x00, 0xD7, 0x00]).unwrap();
        assert!((r.speed_mps.unwrap() - 32.0 / 3.6).abs() < 1e-9);
        assert_eq!(r.cadence_rpm, Some(90.0));
        assert_eq!(r.power_watts, Some(215.0));
        assert_eq!(r.heart_rate_bpm, None);
    }

    #[test]
    fn decodes_indoor_bike_after_skipped_fields() {
        // More data (no speed), distance (bit 4) 1234 m, resistance (bit 5), power 180 W,
        // energy (bit 8) skipped, heart rate (bit 9) 142.
        let r = indoor_bike(&[0x71, 0x03, 0xD2, 0x04, 0x00, 0x0A, 0x00, 0xB4, 0x00, 1, 2, 3, 4, 5, 142]).unwrap();
        assert_eq!(r.speed_mps, None);
        assert_eq!(r.distance_meters, Some(1234.0));
        assert_eq!(r.power_watts, Some(180.0));
        assert_eq!(r.heart_rate_bpm, Some(142.0));
    }

    #[test]
    fn rejects_truncated_indoor_bike_data() {
        assert!(indoor_bike(&[0x44, 0x00, 0x80, 0x0C, 0xB4]).is_err());
    }

    #[test]
    fn decodes_running_speed_cadence() {
        // 3.0 m/s (768/256), 172 spm, stride length present, total distance 1234.5 m.
        let r = running(&[0x03, 0x00, 0x03, 172, 0x64, 0x00, 0x39, 0x30, 0x00, 0x00]).unwrap();
        assert!((r.speed_mps - 3.0).abs() < 1e-9);
        assert_eq!(r.cadence_spm, 172.0);
        assert_eq!(r.distance_meters, Some(1234.5));
        let bare = running(&[0x00, 0x00, 0x02, 160]).unwrap();
        assert_eq!(bare.distance_meters, None);
    }

    #[test]
    fn decodes_ftms_speed_and_incline() {
        let r = treadmill(&[0x0C, 0x00, 0xE8, 0x03, 0x01, 0x00, 0x00, 0x32, 0x00, 0x00, 0x00]).unwrap();
        assert!((r.speed_mps.unwrap() - 10.0 / 3.6).abs() < 0.001);
        assert_eq!(r.incline_percent, Some(5.0));
        assert_eq!(r.distance_meters, Some(1.0));
    }

    #[test]
    fn decodes_ftms_total_distance() {
        let r = treadmill(&[0x04, 0x00, 0xE8, 0x03, 0x39, 0x30, 0x00]).unwrap();
        assert_eq!(r.distance_meters, Some(12_345.0));
        assert_eq!(r.incline_percent, None, "absent fields are None, not zero");
    }

    #[test]
    fn decodes_ftms_heart_rate_and_power() {
        // Speed 10.80 km/h, heart rate (bit 8) 150, force + power (bit 12) 260 W.
        let r = treadmill(&[0x00, 0x11, 0x38, 0x04, 150, 0x00, 0x00, 0x04, 0x01]).unwrap();
        assert!((r.speed_mps.unwrap() - 3.0).abs() < 1e-9);
        assert_eq!(r.heart_rate_bpm, Some(150.0));
        assert_eq!(r.power_watts, Some(260.0));
    }

    #[test]
    fn more_data_flag_omits_speed() {
        let r = treadmill(&[0x01, 0x00]).unwrap();
        assert_eq!(r.speed_mps, None);
    }

    #[test]
    fn decodes_cycling_power() {
        assert_eq!(cycling_power(&[0, 0, 0x2c, 0x01]).unwrap().power_watts, 300.0);
    }

    #[test]
    fn decodes_cadence() {
        // Crank flag only: 1536 / 1024 * 60 = 90.
        assert_eq!(cadence(&[0x02, 0x00, 0x06, 0, 0]).unwrap().cadence_rpm, Some(90.0));
        assert_eq!(cadence(&[0x00]).unwrap().cadence_rpm, None);
    }

    #[test]
    fn decodes_heart_rate_both_formats() {
        assert_eq!(heart_rate(&[0x00, 72]).unwrap().bpm, 72.0);
        assert_eq!(heart_rate(&[0x01, 0x2C, 0x01]).unwrap().bpm, 300.0);
    }

    #[test]
    fn a_strap_without_skin_contact_reads_zero() {
        assert_eq!(heart_rate(&[0x06, 72]).unwrap().bpm, 72.0, "contact detected");
        assert_eq!(heart_rate(&[0x04, 72]).unwrap().bpm, 0.0, "contact lost");
        assert_eq!(heart_rate(&[0x02, 72]).unwrap().bpm, 72.0, "contact not reported");
    }

    #[test]
    fn truncated_packets_say_which_field_ran_out() {
        assert_eq!(
            treadmill(&[0x04, 0x00, 0xE8, 0x03, 0x39]),
            Err(DecodeError::Truncated { field: "total distance".into(), needed: 7, len: 5 })
        );
        assert_eq!(
            heart_rate(&[]),
            Err(DecodeError::Truncated { field: "flags".into(), needed: 1, len: 0 })
        );
        assert!(cadence(&[0x02]).is_err());
        assert!(cycling_power(&[0, 0, 1]).is_err());
        let message = treadmill(&[0x00, 0x00, 0x10]).unwrap_err().to_string();
        assert_eq!(message, "speed needs 4 bytes but the packet has 3");
    }

    #[test]
    fn encodes_control_point_commands() {
        assert_eq!(encode_request_control(), vec![0x00]);
        assert_eq!(encode_set_target_power(250), vec![0x05, 0xFA, 0x00]);
        assert_eq!(encode_set_target_power(100_000), vec![0x05, 0xFF, 0x7F], "clamps to sint16");
        assert_eq!(encode_stop(), vec![0x08, 0x01]);
    }

    #[test]
    fn decodes_control_response() {
        assert_eq!(decode_control_response(vec![0x80, 0x05, 0x01]), ControlResult::Success);
        assert_eq!(decode_control_response(vec![0x80, 0x05, 0x05]), ControlResult::ControlNotPermitted);
        assert_eq!(decode_control_response(vec![0x80, 0x05, 0x09]), ControlResult::Unexpected { code: 9 });
        assert_eq!(decode_control_response(vec![0x00, 0x05]), ControlResult::Unexpected { code: 0 });
    }
}
