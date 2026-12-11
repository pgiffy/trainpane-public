//! Which peripherals the app offers to connect to.

/// Services the app reads, as their short (16-bit) or full UUIDs. A peripheral that
/// advertises any of them is offered whatever it's called: that covers most smart
/// trainers, spin bikes, treadmills, power meters, cadence sensors, footpods and
/// heart-rate straps, from any maker.
const SUPPORTED_SERVICES: [&str; 7] = [
    "1826", // Fitness Machine (FTMS): trainers, bikes, treadmills
    "1818", // Cycling Power: trainers, power pedals and cranks
    "1816", // Cycling Speed and Cadence
    "180D", // Heart Rate: straps, armbands, watches broadcasting HR
    "1814", // Running Speed and Cadence: footpods
    "FC82", // Zwift Ride controllers
    "00000001-19CA-4651-86E5-FA29DCDD09D1", // older Zwift controllers
];

/// Some devices leave their services out of the advertisement, so known fitness brands
/// and models are also matched by name, case-insensitively anywhere in it.
const KNOWN_NAMES: [&str; 22] = [
    "kickr", "wahoo", "tickr", "tacx", "elite", "suito", "direto", "saris", "jetblack",
    "zwift", "coros", "polar", "hrm", "stryd", "runpod", "assioma", "stages", "4iiii",
    "quarq", "wattbike", "schwinn", "bowflex",
];

/// The Bluetooth SIG base UUID: `0000xxxx-0000-1000-8000-00805F9B34FB` is service `xxxx`.
const SIG_BASE_SUFFIX: &str = "-0000-1000-8000-00805F9B34FB";

fn short_form(uuid: &str) -> String {
    let uuid = uuid.trim().to_uppercase();
    match uuid.strip_suffix(SIG_BASE_SUFFIX) {
        Some(head) if head.len() == 8 && head.starts_with("0000") => head[4..].to_string(),
        _ => uuid,
    }
}

/// Whether to list a peripheral. With `show_all`, any device with a name is listed, for
/// equipment this list doesn't know; the app still reads only the services above from it.
#[uniffi::export]
pub fn device_accepted(name: Option<String>, advertised_services: Vec<String>, show_all: bool) -> bool {
    let name = name.unwrap_or_default().trim().to_lowercase();
    let advertises_supported = advertised_services
        .iter()
        .map(|uuid| short_form(uuid))
        .any(|uuid| SUPPORTED_SERVICES.contains(&uuid.as_str()));
    advertises_supported
        || (!name.is_empty() && (show_all || KNOWN_NAMES.iter().any(|known| name.contains(known))))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn services(list: &[&str]) -> Vec<String> {
        list.iter().map(|s| s.to_string()).collect()
    }

    #[test]
    fn accepts_anything_advertising_a_supported_service() {
        assert!(device_accepted(Some("Garmin HRM".into()), services(&["180D"]), false));
        assert!(device_accepted(None, services(&["180D"]), false), "a strap that advertises no name");
        assert!(device_accepted(Some("Neo 2T 12345".into()), services(&["1818", "1826"]), false));
        assert!(device_accepted(Some("IC Bike".into()), services(&["1826"]), false), "a spin bike with FTMS");
        assert!(device_accepted(Some("RS200-123".into()), services(&["1818"]), false), "power pedals");
        assert!(device_accepted(Some("Footpod".into()), services(&["1814"]), false));
        assert!(device_accepted(None, services(&["fc82"]), false), "case doesn't matter");
        assert!(device_accepted(None, services(&["00000001-19ca-4651-86e5-fa29dcdd09d1"]), false));
    }

    #[test]
    fn reads_full_sig_uuids() {
        assert!(device_accepted(None, services(&["0000180D-0000-1000-8000-00805F9B34FB"]), false));
        assert!(!device_accepted(None, services(&["0000180F-0000-1000-8000-00805F9B34FB"]), false), "battery only");
    }

    #[test]
    fn accepts_known_names_without_services() {
        assert!(device_accepted(Some("KICKR RUN 1A2B".into()), vec![], false));
        assert!(device_accepted(Some("KICKR SNAP 77".into()), vec![], false));
        assert!(device_accepted(Some("Tacx Flux 2 1234".into()), vec![], false));
        assert!(device_accepted(Some("SUITO-T 5678".into()), vec![], false));
        assert!(device_accepted(Some("Zwift Hub".into()), vec![], false));
        assert!(device_accepted(Some("Stryd".into()), vec![], false));
        assert!(device_accepted(Some("COROS HRM".into()), vec![], false));
    }

    #[test]
    fn hides_everything_else_unless_showing_all() {
        assert!(!device_accepted(Some("Peter's AirPods".into()), services(&["180F"]), false));
        assert!(!device_accepted(Some("ECH-SPORT-1234".into()), vec![], false), "Echelon: proprietary");
        assert!(device_accepted(Some("ECH-SPORT-1234".into()), vec![], true));
        assert!(!device_accepted(Some("   ".into()), vec![], true), "unnamed noise stays hidden");
        assert!(!device_accepted(None, vec![], true));
    }
}
