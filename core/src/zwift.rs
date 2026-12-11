//! Zwift Ride handlebar controls. The controllers speak Zwift's own BLE protocol rather
//! than a SIG profile: the app writes `RideOn` to the sync RX characteristic, and button
//! state then arrives on the async characteristic as one message-type byte followed by a
//! protobuf `RideKeyPadStatus`. Layout as documented by SwiftControl
//! (github.com/jonasbark/swiftcontrol).

/// Written to the sync RX characteristic to start the controller talking.
pub const RIDE_ON: [u8; 6] = *b"RideOn";
/// First byte of an async message carrying button state.
const RIDE_NOTIFICATION: u8 = 0x23;
/// An analog paddle counts as pressed at this deflection (the paddles report −100…100).
const PADDLE_THRESHOLD: i32 = 25;

/// Button bits in `RideKeyPadStatus.buttonMap`. The controller sends a bit *cleared* while
/// its button is held; `RideControls.pressed` flips that so a set bit means pressed.
pub mod button {
    pub const LEFT: u32 = 0x00001;
    pub const UP: u32 = 0x00002;
    pub const RIGHT: u32 = 0x00004;
    pub const DOWN: u32 = 0x00008;
    pub const A: u32 = 0x00010;
    pub const B: u32 = 0x00020;
    pub const Y: u32 = 0x00040;
    pub const Z: u32 = 0x00080;
    pub const SHIFT_UP_LEFT: u32 = 0x00100;
    pub const SHIFT_DOWN_LEFT: u32 = 0x00200;
    pub const POWERUP_LEFT: u32 = 0x00400;
    pub const ON_OFF_LEFT: u32 = 0x00800;
    pub const SHIFT_UP_RIGHT: u32 = 0x01000;
    pub const SHIFT_DOWN_RIGHT: u32 = 0x02000;
    pub const POWERUP_RIGHT: u32 = 0x04000;
    pub const ON_OFF_RIGHT: u32 = 0x08000;
    pub const ALL: u32 = 0x0FFFF;
}

/// One button-state message from a Zwift Ride.
#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct RideControls {
    /// Held buttons, one bit each as in [`button`]; set means pressed.
    pub pressed: u32,
    /// Analog paddle deflection, −100…100, 0 when the message carried none.
    pub left_paddle: i32,
    pub right_paddle: i32,
}

/// The bytes to write to the sync RX characteristic once notifications are on.
#[uniffi::export]
pub fn zwift_ride_handshake() -> Vec<u8> {
    RIDE_ON.to_vec()
}

/// Decodes an async-characteristic message. `None` for anything that is not button state
/// (battery, keep-alive, log data) or that does not parse.
#[uniffi::export]
pub fn decode_zwift_ride(bytes: Vec<u8>) -> Option<RideControls> {
    let (&kind, body) = bytes.split_first()?;
    if kind != RIDE_NOTIFICATION {
        return None;
    }
    // An absent buttonMap means nothing reported held, not protobuf's default of zero
    // (which would read as every button pressed).
    let mut released = button::ALL;
    let mut paddles = Vec::new();
    for field in Fields::new(body) {
        match field? {
            (1, Value::Varint(map)) => released = map as u32,
            (_, Value::Bytes(nested)) => collect_paddles(nested, &mut paddles)?,
            _ => {}
        }
    }
    let paddle = |location: u64| paddles.iter().find(|(l, _)| *l == location).map_or(0, |(_, v)| *v);
    Some(RideControls { pressed: !released & button::ALL, left_paddle: paddle(0), right_paddle: paddle(1) })
}

/// Steering from the controls: −1 left, 1 right, 0 straight (or both sides at once). The
/// left controller's ◀ button and paddle steer left; the right one's ▶ button and paddle
/// steer right. The shifters shift gears instead (`zwift_ride_shift`).
#[uniffi::export]
pub fn zwift_ride_steer(controls: RideControls) -> i8 {
    let left = controls.pressed & button::LEFT != 0
        || controls.left_paddle.abs() >= PADDLE_THRESHOLD;
    let right = controls.pressed & button::RIGHT != 0
        || controls.right_paddle.abs() >= PADDLE_THRESHOLD;
    right as i8 - left as i8
}

/// A virtual gear change from the shifters: 1 harder, −1 easier, 0 for neither or both.
/// With `both_controllers`, the side decides, as on a road bike: either shifter on the
/// right controller shifts up, either on the left shifts down. A lone controller has no
/// other side, so its own up and down buttons shift up and down. `previous` is the last
/// message's `pressed`, so a held shifter shifts once.
#[uniffi::export]
pub fn zwift_ride_shift(previous: u32, pressed: u32, both_controllers: bool) -> i8 {
    let new = pressed & !previous;
    let (harder, easier) = if both_controllers {
        (button::SHIFT_UP_RIGHT | button::SHIFT_DOWN_RIGHT, button::SHIFT_UP_LEFT | button::SHIFT_DOWN_LEFT)
    } else {
        (button::SHIFT_UP_LEFT | button::SHIFT_UP_RIGHT, button::SHIFT_DOWN_LEFT | button::SHIFT_DOWN_RIGHT)
    };
    (new & harder != 0) as i8 - (new & easier != 0) as i8
}

/// True when `pressed` newly holds the button that switches the Territory game's
/// autopilot on or off: Y, on the right controller. `previous` is the last message's
/// `pressed`, so a held button counts once.
#[uniffi::export]
pub fn zwift_ride_autopilot_pressed(previous: u32, pressed: u32) -> bool {
    pressed & !previous & button::Y != 0
}

/// Paddles are `RideAnalogKeyPress { location = 1; sint32 value = 2 }`, either directly in
/// a length-delimited field or wrapped in a group message; both shapes are accepted.
fn collect_paddles(bytes: &[u8], out: &mut Vec<(u64, i32)>) -> Option<()> {
    let (mut location, mut value) = (None, None);
    for field in Fields::new(bytes) {
        match field? {
            (1, Value::Varint(v)) => location = Some(v),
            (2, Value::Varint(v)) => value = Some(((v >> 1) as i64 ^ -((v & 1) as i64)) as i32),
            (_, Value::Bytes(nested)) => collect_paddles(nested, out)?,
            _ => {}
        }
    }
    if let Some(location) = location {
        out.push((location, value.unwrap_or(0)));
    }
    Some(())
}

enum Value<'a> {
    Varint(u64),
    Bytes(&'a [u8]),
    Fixed,
}

/// Just enough protobuf wire format to walk a message's fields.
struct Fields<'a> {
    bytes: &'a [u8],
}

impl<'a> Fields<'a> {
    fn new(bytes: &'a [u8]) -> Self {
        Self { bytes }
    }

    fn varint(&mut self) -> Option<u64> {
        let mut value = 0u64;
        for shift in (0..64).step_by(7) {
            let (&byte, rest) = self.bytes.split_first()?;
            self.bytes = rest;
            value |= u64::from(byte & 0x7F) << shift;
            if byte & 0x80 == 0 {
                return Some(value);
            }
        }
        None
    }

    fn take(&mut self, n: usize) -> Option<&'a [u8]> {
        if self.bytes.len() < n {
            return None;
        }
        let (head, rest) = self.bytes.split_at(n);
        self.bytes = rest;
        Some(head)
    }
}

impl<'a> Iterator for Fields<'a> {
    /// `None` inside means the message is malformed.
    type Item = Option<(u64, Value<'a>)>;

    fn next(&mut self) -> Option<Self::Item> {
        if self.bytes.is_empty() {
            return None;
        }
        let parsed = (|| {
            let key = self.varint()?;
            let value = match key & 7 {
                0 => Value::Varint(self.varint()?),
                1 => self.take(8).map(|_| Value::Fixed)?,
                2 => {
                    let len = usize::try_from(self.varint()?).ok()?;
                    Value::Bytes(self.take(len)?)
                }
                5 => self.take(4).map(|_| Value::Fixed)?,
                _ => return None,
            };
            Some((key >> 3, value))
        })();
        if parsed.is_none() {
            self.bytes = &[];
        }
        Some(parsed)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn varint(mut v: u64) -> Vec<u8> {
        let mut out = Vec::new();
        loop {
            let byte = (v & 0x7F) as u8;
            v >>= 7;
            if v == 0 {
                out.push(byte);
                return out;
            }
            out.push(byte | 0x80);
        }
    }

    fn message(map: Option<u32>, paddles: &[(u64, i32)], grouped: bool) -> Vec<u8> {
        let mut out = vec![RIDE_NOTIFICATION];
        if let Some(map) = map {
            out.push(0x08);
            out.extend(varint(map.into()));
        }
        let mut presses = Vec::new();
        for &(location, value) in paddles {
            let mut press = vec![0x08];
            press.extend(varint(location));
            press.push(0x10);
            press.extend(varint(((value << 1) ^ (value >> 31)) as u32 as u64));
            presses.push(press);
        }
        if grouped {
            let mut group = Vec::new();
            for press in presses {
                group.push(0x0A);
                group.extend(varint(press.len() as u64));
                group.extend(press);
            }
            out.push(0x12);
            out.extend(varint(group.len() as u64));
            out.extend(group);
        } else {
            for press in presses {
                out.push(0x1A);
                out.extend(varint(press.len() as u64));
                out.extend(press);
            }
        }
        out
    }

    #[test]
    fn idle_controller_has_nothing_pressed() {
        let controls = decode_zwift_ride(message(Some(button::ALL), &[], false)).unwrap();
        assert_eq!(controls, RideControls { pressed: 0, left_paddle: 0, right_paddle: 0 });
        assert_eq!(zwift_ride_steer(controls), 0);
        assert_eq!(decode_zwift_ride(message(None, &[], false)).unwrap().pressed, 0);
    }

    #[test]
    fn a_cleared_bit_is_a_pressed_button() {
        let controls = decode_zwift_ride(message(Some(button::ALL & !button::LEFT), &[], false)).unwrap();
        assert_eq!(controls.pressed, button::LEFT);
        assert_eq!(zwift_ride_steer(controls), -1);
        let controls = decode_zwift_ride(message(Some(button::ALL & !button::RIGHT), &[], false)).unwrap();
        assert_eq!(zwift_ride_steer(controls), 1);
        let controls = decode_zwift_ride(message(Some(button::ALL & !button::SHIFT_DOWN_RIGHT), &[], false)).unwrap();
        assert_eq!(zwift_ride_steer(controls), 0, "shifters shift, they don't steer");
        let both = button::ALL & !button::LEFT & !button::RIGHT;
        assert_eq!(zwift_ride_steer(decode_zwift_ride(message(Some(both), &[], false)).unwrap()), 0);
    }

    #[test]
    fn shifters_shift_once_per_press() {
        assert_eq!(zwift_ride_shift(0, button::SHIFT_UP_RIGHT, false), 1);
        assert_eq!(zwift_ride_shift(0, button::SHIFT_UP_LEFT, false), 1);
        assert_eq!(zwift_ride_shift(0, button::SHIFT_DOWN_LEFT, false), -1);
        assert_eq!(zwift_ride_shift(button::SHIFT_UP_RIGHT, button::SHIFT_UP_RIGHT, false), 0, "held, not pressed again");
        assert_eq!(zwift_ride_shift(0, button::SHIFT_UP_RIGHT | button::SHIFT_DOWN_RIGHT, false), 0);
        assert_eq!(zwift_ride_shift(0, button::LEFT, false), 0);
    }

    #[test]
    fn with_both_controllers_the_side_picks_the_direction() {
        assert_eq!(zwift_ride_shift(0, button::SHIFT_UP_RIGHT, true), 1);
        assert_eq!(zwift_ride_shift(0, button::SHIFT_DOWN_RIGHT, true), 1);
        assert_eq!(zwift_ride_shift(0, button::SHIFT_UP_LEFT, true), -1);
        assert_eq!(zwift_ride_shift(0, button::SHIFT_DOWN_LEFT, true), -1);
        assert_eq!(zwift_ride_shift(button::SHIFT_DOWN_RIGHT, button::SHIFT_DOWN_RIGHT, true), 0, "held, not pressed again");
        assert_eq!(zwift_ride_shift(0, button::SHIFT_UP_RIGHT | button::SHIFT_UP_LEFT, true), 0);
    }

    #[test]
    fn y_toggles_autopilot_once_per_press() {
        assert!(zwift_ride_autopilot_pressed(0, button::Y));
        assert!(!zwift_ride_autopilot_pressed(button::Y, button::Y), "held, not pressed again");
        assert!(!zwift_ride_autopilot_pressed(button::Y, 0));
        assert!(zwift_ride_autopilot_pressed(button::LEFT, button::LEFT | button::Y));
        assert_eq!(zwift_ride_steer(RideControls { pressed: button::Y, left_paddle: 0, right_paddle: 0 }), 0, "Y doesn't steer");
    }

    #[test]
    fn paddles_steer_in_either_message_shape() {
        for grouped in [false, true] {
            let controls = decode_zwift_ride(message(Some(button::ALL), &[(0, -100), (1, 10)], grouped)).unwrap();
            assert_eq!((controls.left_paddle, controls.right_paddle), (-100, 10));
            assert_eq!(zwift_ride_steer(controls), -1, "grouped: {grouped}");
            let controls = decode_zwift_ride(message(Some(button::ALL), &[(1, 60)], grouped)).unwrap();
            assert_eq!(zwift_ride_steer(controls), 1);
        }
    }

    #[test]
    fn other_messages_and_garbage_are_ignored() {
        assert_eq!(decode_zwift_ride(vec![]), None);
        assert_eq!(decode_zwift_ride(vec![0x19, 0x08, 0x5A]), None, "battery");
        assert_eq!(decode_zwift_ride(vec![0x15]), None, "keep-alive");
        assert_eq!(decode_zwift_ride(vec![RIDE_NOTIFICATION, 0x08, 0xFF]), None, "truncated varint");
        assert_eq!(decode_zwift_ride(vec![RIDE_NOTIFICATION, 0x1A, 0x09, 0x08]), None, "short field");
        assert_eq!(zwift_ride_handshake(), b"RideOn".to_vec());
    }
}
