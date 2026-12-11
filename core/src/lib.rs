//! Platform-independent core of TrainPane: BLE packet decoding, FTMS control-point
//! commands, structured workout plans and ERG decisions, distance tracking, workout
//! recording and the push payload, the 3-second power readout, Zwift Ride controller decoding, virtual gearing, the
//! Territory game, and
//! log forwarding. Each app (macOS today; Windows and
//! iOS later) owns only its Bluetooth stack and UI, and calls this through UniFFI-generated
//! bindings — `make bindings` writes the Swift ones.

uniffi::setup_scaffolding!();

pub mod decode;
pub mod device;
pub mod equipment;
pub mod distance;
pub mod gearing;
pub mod landscape;
pub mod links;
pub mod logging;
pub mod plan;
pub mod recording;
pub mod smoothing;
pub mod tcx;
pub mod usage;
pub mod territory;
pub mod zwift;
