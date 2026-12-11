//! Territory: a top-down capture game for the Territory panel. The rider moves forward at
//! the speed their power would hold on a flat road (the Landscape panel's virtual speed)
//! and steers left or right. Outside their own ground they leave a trail; closing it —
//! back into their ground, or across the trail itself — captures the trail and everything
//! it encloses, including ground other riders held.
//!
//! One player on a large board, shared with a few bots that ride and capture too. Riding
//! over another rider's trail cuts it: the trail vanishes and its captures with it. The
//! board is the player's own: [`TerritoryGame::snapshot`] and [`TerritoryGame::load`] turn
//! it into bytes the app keeps on the server, so ground carries over between sessions.

use std::f64::consts::{PI, TAU};
use std::sync::Mutex;

use crate::landscape::virtual_speed_mps;

/// Metres of road per cell.
pub const CELL_METERS: f64 = 2.0;
/// Turn rate while steering, radians per second.
const TURN_RATE: f64 = PI * 2.0 / 3.0;
/// Longer gaps between steps are a stall, not riding.
const MAX_STEP_SECONDS: f64 = 0.25;
/// Movement is applied in slices no longer than this (in cells), so no cell is skipped.
const SUB_STEP_CELLS: f64 = 0.4;
/// Side of the square of ground a rider starts on.
const START_SIZE: i64 = 7;
/// Hitting the trail closer behind than this is the rider's own wheel, not a closed loop.
const MIN_LOOP_CELLS: usize = 6;
/// Bots riding alongside the player. Rider 0 is the player, riders 1… are bots.
pub const BOT_COUNT: usize = 5;
/// A bot farther than this (in cells) from the player has been left behind and starts
/// over near them, so there is always someone around.
const BOT_LEASH_CELLS: f64 = 300.0;
/// Where a bot starts, in cells from the player.
const BOT_SPAWN_CELLS: (f64, f64) = (40.0, 140.0);
/// Steady power of each bot; each also surges and eases around it.
const BOT_WATTS: [f64; BOT_COUNT] = [150.0, 175.0, 195.0, 215.0, 240.0];
/// What the leaderboard and the board call each bot.
const BOT_NAMES: [&str; BOT_COUNT] = ["Ada", "Bram", "Cleo", "Dex", "Esme"];
const SNAPSHOT_MAGIC: &[u8; 4] = b"TPT1";

/// One cell of [`TerritoryFrame::cells`] as the app draws it.
pub mod cell {
    /// Low bits: who owns the cell (or, with [`TRAIL`], whose trail it is). 0 is nobody,
    /// 1 the player, 2… the bots.
    pub const OWNER_MASK: u8 = 0x0F;
    pub const PLAYER: u8 = 1;
    /// A trail; the owner bits say whose.
    pub const TRAIL: u8 = 0x10;
    /// Part of the player's most recent capture, for the highlight.
    pub const FRESH: u8 = 0x20;
}

#[derive(Debug, Clone, PartialEq, thiserror::Error, uniffi::Error)]
#[uniffi(flat_error)]
pub enum TerritoryError {
    #[error("{0}")]
    Invalid(String),
}

#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct TerritoryInput {
    /// Seconds on any monotonic clock.
    pub now: f64,
    pub power_watts: f64,
    /// −1 left, 0 straight, 1 right.
    pub steer: i8,
    /// Ride loops out of the player's ground and back on its own, as the bots do; `steer`
    /// still takes over while it's held.
    pub autopilot: bool,
    /// Cells of board to return around the player; the frame is centred on them.
    pub view_width: u32,
    pub view_height: u32,
}

/// Another rider on the board: one of the bots.
#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct TerritoryRider {
    /// The owner bits of its cells.
    pub id: u8,
    pub name: String,
    pub x: f64,
    pub y: f64,
    pub heading: f64,
    pub speed_mps: f64,
    pub power_watts: f64,
    pub owned_fraction: f64,
    /// Cells of ground held.
    pub owned_cells: u32,
}

#[derive(Debug, Clone, PartialEq, uniffi::Record)]
pub struct TerritoryFrame {
    /// The whole board, in cells.
    pub width: u32,
    pub height: u32,
    /// The window `cells` covers: its top-left cell (may be off the board) and size.
    pub view_x: i32,
    pub view_y: i32,
    pub view_width: u32,
    pub view_height: u32,
    /// Row-major, `view_width × view_height`, encoded as in [`cell`]. Off-board cells are 0.
    pub cells: Vec<u8>,
    /// Player position in cells; (0, 0) is the board's top-left corner.
    pub x: f64,
    pub y: f64,
    /// Radians; 0 faces +x, increasing turns clockwise on screen (y grows downward).
    pub heading: f64,
    pub speed_mps: f64,
    /// The power the speed came from.
    pub power_watts: f64,
    /// Share of the board the player owns, 0…1.
    pub owned_fraction: f64,
    /// Cells of ground the player holds.
    pub owned_cells: u32,
    /// The player's place by ground owned, 1 = most, out of `1 + riders.len()`.
    pub rank: u32,
    /// The player's captures this session; a change means a new highlight.
    pub captures: u32,
    /// Cells won by the player's most recent capture.
    pub last_capture_cells: u32,
    /// Times a bot cut the player's trail this session; a change means a warning.
    pub trail_cuts: u32,
    pub riders: Vec<TerritoryRider>,
    /// Goes up whenever ground changes hands, so the app knows the board needs saving.
    pub revision: u64,
}

#[derive(Debug, Clone, Copy)]
struct Bounds {
    x0: usize,
    y0: usize,
    x1: usize,
    y1: usize,
}

#[derive(Debug, Clone)]
struct Bot {
    watts: f64,
    phase: f64,
}

#[derive(Debug, Clone)]
struct Rider {
    x: f64,
    y: f64,
    heading: f64,
    speed: f64,
    power: f64,
    current: usize,
    /// Trail cells in the order they were laid.
    trail: Vec<usize>,
    owned: u32,
    /// Holds every cell the rider owns, maybe more: it never shrinks when ground is lost.
    bounds: Option<Bounds>,
    /// Where autopilot heads next, nearest last.
    route: Vec<(f64, f64)>,
    /// The last place the rider stood on its own ground, for autopilot to go back to.
    anchor: (f64, f64),
    bot: Option<Bot>,
}

#[derive(Debug)]
struct Game {
    width: usize,
    height: usize,
    /// Rider id + 1 per cell, 0 for nobody.
    owner: Vec<u8>,
    /// Rider id + 1 of the trail on each cell, 0 for none.
    trail: Vec<u8>,
    fresh: Vec<bool>,
    fresh_cells: Vec<usize>,
    /// Flood-fill marks: a cell is marked when it holds the current `generation`.
    mark: Vec<u32>,
    generation: u32,
    riders: Vec<Rider>,
    last_now: Option<f64>,
    rng: u64,
    captures: u32,
    last_capture_cells: u32,
    trail_cuts: u32,
    revision: u64,
}

impl Game {
    fn empty(width: usize, height: usize) -> Self {
        let (width, height) = (width.max(START_SIZE as usize + 2), height.max(START_SIZE as usize + 2));
        let n = width * height;
        Game {
            width,
            height,
            owner: vec![0; n],
            trail: vec![0; n],
            fresh: vec![false; n],
            fresh_cells: Vec::new(),
            mark: vec![0; n],
            generation: 0,
            riders: Vec::new(),
            last_now: None,
            rng: 0x9E37_79B9_7F4A_7C15,
            captures: 0,
            last_capture_cells: 0,
            trail_cuts: 0,
            revision: 0,
        }
    }

    /// The player on a start square in the middle, bots around them.
    fn new(width: usize, height: usize) -> Self {
        let mut game = Game::empty(width, height);
        let (x, y) = (game.width as f64 / 2.0, game.height as f64 / 2.0);
        game.riders.push(game.rider_at(x, y, 0.0, None));
        game.plant(0, true);
        game.add_bots();
        game
    }

    fn rider_at(&self, x: f64, y: f64, heading: f64, bot: Option<Bot>) -> Rider {
        Rider {
            x, y, heading,
            speed: 0.0,
            power: 0.0,
            current: self.index(x, y),
            trail: Vec::new(),
            owned: 0,
            bounds: None,
            route: Vec::new(),
            anchor: (x, y),
            bot,
        }
    }

    fn add_bots(&mut self) {
        while self.riders.len() <= BOT_COUNT {
            let i = self.riders.len();
            let bot = Bot { watts: BOT_WATTS[i - 1], phase: i as f64 * 1.7 };
            let rider = self.rider_at(0.0, 0.0, 0.0, Some(bot));
            self.riders.push(rider);
            self.respawn_bot(i);
        }
    }

    fn index(&self, x: f64, y: f64) -> usize {
        let cx = (x.floor() as i64).clamp(0, self.width as i64 - 1) as usize;
        let cy = (y.floor() as i64).clamp(0, self.height as i64 - 1) as usize;
        cy * self.width + cx
    }

    fn random(&mut self) -> f64 {
        // xorshift64*: deterministic, so tests and bots behave the same every run.
        self.rng ^= self.rng >> 12;
        self.rng ^= self.rng << 25;
        self.rng ^= self.rng >> 27;
        (self.rng.wrapping_mul(0x2545_F491_4F6C_DD1D) >> 11) as f64 / (1u64 << 53) as f64
    }

    fn random_between(&mut self, (low, high): (f64, f64)) -> f64 {
        low + (high - low) * self.random()
    }

    fn clamp_point(&self, x: f64, y: f64) -> (f64, f64) {
        (x.clamp(2.0, self.width as f64 - 3.0), y.clamp(2.0, self.height as f64 - 3.0))
    }

    fn set_owner(&mut self, c: usize, r: usize) {
        let old = self.owner[c];
        if old as usize == r + 1 {
            return;
        }
        if old != 0 {
            self.riders[old as usize - 1].owned -= 1;
        }
        self.owner[c] = r as u8 + 1;
        let (x, y) = (c % self.width, c / self.width);
        let rider = &mut self.riders[r];
        rider.owned += 1;
        rider.bounds = Some(match rider.bounds {
            None => Bounds { x0: x, y0: y, x1: x, y1: y },
            Some(b) => Bounds { x0: b.x0.min(x), y0: b.y0.min(y), x1: b.x1.max(x), y1: b.y1.max(y) },
        });
    }

    /// A start square under rider `r`. The player's takes whatever is there; a bot's
    /// leaves the player's ground alone.
    fn plant(&mut self, r: usize, take_all: bool) {
        self.cut(r);
        let (cx, cy) = (self.riders[r].x.floor() as i64, self.riders[r].y.floor() as i64);
        let half = START_SIZE / 2;
        let mut changed = false;
        for y in (cy - half).max(0)..=(cy + half).min(self.height as i64 - 1) {
            for x in (cx - half).max(0)..=(cx + half).min(self.width as i64 - 1) {
                let c = y as usize * self.width + x as usize;
                if self.owner[c] as usize != r + 1 && (take_all || self.owner[c] != cell::PLAYER) {
                    self.set_owner(c, r);
                    changed = true;
                }
            }
        }
        if changed {
            self.revision += 1;
        }
    }

    /// Puts bot `r` somewhere near the player on a fresh start square.
    fn respawn_bot(&mut self, r: usize) {
        let (px, py) = (self.riders[0].x, self.riders[0].y);
        let mut spot = self.clamp_point(px + BOT_SPAWN_CELLS.1, py);
        for _ in 0..20 {
            let angle = self.random() * TAU;
            let distance = self.random_between(BOT_SPAWN_CELLS);
            let (x, y) = self.clamp_point(px + angle.cos() * distance, py + angle.sin() * distance);
            spot = (x, y);
            if self.owner[self.index(x, y)] != cell::PLAYER {
                break;
            }
        }
        let heading = self.random() * TAU;
        let rider = &mut self.riders[r];
        rider.x = spot.0;
        rider.y = spot.1;
        rider.heading = heading;
        rider.route.clear();
        rider.anchor = spot;
        self.riders[r].current = self.index(spot.0, spot.1);
        self.plant(r, false);
    }

    fn step(&mut self, input: &TerritoryInput) {
        let dt = self.last_now.map_or(0.0, |last| (input.now - last).clamp(0.0, MAX_STEP_SECONDS));
        self.last_now = Some(input.now);

        let player = &mut self.riders[0];
        player.power = input.power_watts.max(0.0);
        player.speed = virtual_speed_mps(player.power);
        if input.steer != 0 || !input.autopilot {
            player.heading = (player.heading + f64::from(input.steer.signum()) * TURN_RATE * dt).rem_euclid(TAU);
            // Steering by hand drops the plan; autopilot makes a new one from wherever
            // the rider is when they let go.
            player.route.clear();
        } else {
            self.autosteer(0, dt);
        }
        self.ride(0, dt);
        if self.riders[0].owned == 0 && self.riders[0].trail.is_empty() {
            self.plant(0, true);
        }

        for r in 1..self.riders.len() {
            let (dx, dy) = (self.riders[r].x - self.riders[0].x, self.riders[r].y - self.riders[0].y);
            if dx.hypot(dy) > BOT_LEASH_CELLS {
                self.respawn_bot(r);
            }
            let bot = self.riders[r].bot.clone().expect("riders after the player are bots");
            let rider = &mut self.riders[r];
            rider.power = bot.watts * (1.0 + 0.15 * (input.now * 0.4 + bot.phase).sin());
            rider.speed = virtual_speed_mps(rider.power);
            if self.autosteer(r, dt) {
                self.ride(r, dt);
            }
        }
    }

    /// Turns rider `r` along a loose triangle out of its ground and back, a new one each
    /// time round: how the bots ride, and the player on autopilot. False when a bot had to
    /// start over somewhere else instead.
    fn autosteer(&mut self, r: usize, dt: f64) -> bool {
        let home = self.owner[self.riders[r].current] as usize == r + 1;
        let rider = &mut self.riders[r];
        let (x, y) = (rider.x, rider.y);
        if home {
            rider.anchor = (x, y);
        }
        while rider.route.last().is_some_and(|&(wx, wy)| (wx - x).hypot(wy - y) < 1.5) {
            rider.route.pop();
        }
        if rider.route.is_empty() {
            let anchor = rider.anchor;
            let lost = (anchor.0 - x).hypot(anchor.1 - y) < 1.5 && !home;
            if lost && r != 0 {
                // Back where its ground was, and it's gone: start again here, or near
                // the player if the player holds all of it.
                self.plant(r, false);
                if self.riders[r].owned == 0 {
                    self.respawn_bot(r);
                }
                return false;
            }
            if home || lost {
                let out = self.random_between((15.0, 45.0));
                let side = self.random_between((10.0, 35.0));
                let angle = self.random() * TAU;
                let turn = if self.random() < 0.5 { PI / 2.0 } else { -PI / 2.0 };
                let first = self.clamp_point(x + angle.cos() * out, y + angle.sin() * out);
                let second = self.clamp_point(first.0 + (angle + turn).cos() * side, first.1 + (angle + turn).sin() * side);
                self.riders[r].route = vec![(x, y), second, first];
            } else {
                self.riders[r].route.push(anchor);
            }
        }

        let rider = &mut self.riders[r];
        let &(wx, wy) = rider.route.last().unwrap();
        let wanted = (wy - y).atan2(wx - x);
        let turn = (wanted - rider.heading + PI).rem_euclid(TAU) - PI;
        rider.heading = (rider.heading + turn.clamp(-TURN_RATE * dt, TURN_RATE * dt)).rem_euclid(TAU);
        true
    }

    fn ride(&mut self, r: usize, dt: f64) {
        let mut left = self.riders[r].speed * dt / CELL_METERS;
        while left > 0.0 {
            let slice = left.min(SUB_STEP_CELLS);
            left -= slice;
            self.advance(r, slice);
        }
    }

    fn advance(&mut self, r: usize, cells: f64) {
        let rider = &mut self.riders[r];
        let (mut x, mut y) = (rider.x + rider.heading.cos() * cells, rider.y + rider.heading.sin() * cells);
        // The board edge is a wall: bounce off it.
        let (max_x, max_y) = (self.width as f64 - 1e-6, self.height as f64 - 1e-6);
        if !(0.0..=max_x).contains(&x) {
            rider.heading = PI - rider.heading;
            x = x.clamp(0.0, max_x);
        }
        if !(0.0..=max_y).contains(&y) {
            rider.heading = -rider.heading;
            y = y.clamp(0.0, max_y);
        }
        rider.heading = rider.heading.rem_euclid(TAU);
        rider.x = x;
        rider.y = y;
        let next = self.index(x, y);
        if next != self.riders[r].current {
            self.riders[r].current = next;
            self.enter(r, next);
        }
    }

    fn enter(&mut self, r: usize, c: usize) {
        let id = r as u8 + 1;
        let other = self.trail[c];
        if other != 0 && other != id {
            self.cut(other as usize - 1);
        }
        if self.owner[c] == id {
            if !self.riders[r].trail.is_empty() {
                self.capture(r);
            }
        } else if self.trail[c] == id {
            let trail = &self.riders[r].trail;
            let behind = trail.len() - 1 - trail.iter().rposition(|&t| t == c).unwrap_or(0);
            if behind >= MIN_LOOP_CELLS {
                self.capture(r);
            }
        } else {
            self.trail[c] = id;
            self.riders[r].trail.push(c);
        }
    }

    /// Rider `r`'s trail vanishes.
    fn cut(&mut self, r: usize) {
        let id = r as u8 + 1;
        let trail = std::mem::take(&mut self.riders[r].trail);
        if trail.is_empty() {
            return;
        }
        for c in trail {
            if self.trail[c] == id {
                self.trail[c] = 0;
            }
        }
        if r == 0 {
            self.trail_cuts += 1;
        }
    }

    /// The trail becomes ground, then every cell that cannot reach the edge of the
    /// rider's ground without crossing it is enclosed and becomes ground too. Trails
    /// caught inside are cut.
    fn capture(&mut self, r: usize) {
        let id = r as u8 + 1;
        let player = r == 0;
        if player {
            for &c in &self.fresh_cells {
                self.fresh[c] = false;
            }
            self.fresh_cells.clear();
        }
        let trail = std::mem::take(&mut self.riders[r].trail);
        let mut won = trail.len() as u32;
        for &c in &trail {
            self.trail[c] = 0;
            self.set_owner(c, r);
            if player {
                self.fresh[c] = true;
                self.fresh_cells.push(c);
            }
        }

        // Only the rider's bounds, one cell wider, can hold anything enclosed: flood in
        // from that box's edge and whatever the flood can't reach is inside.
        let b = self.riders[r].bounds.expect("the trail was just made ground");
        let w = self.width;
        let (x0, y0) = (b.x0.saturating_sub(1), b.y0.saturating_sub(1));
        let (x1, y1) = ((b.x1 + 1).min(w - 1), (b.y1 + 1).min(self.height - 1));
        self.generation = self.generation.wrapping_add(1);
        if self.generation == 0 {
            self.mark.iter_mut().for_each(|m| *m = 0);
            self.generation = 1;
        }
        let generation = self.generation;
        let mut stack = Vec::new();
        for x in x0..=x1 {
            stack.push(y0 * w + x);
            stack.push(y1 * w + x);
        }
        for y in y0..=y1 {
            stack.push(y * w + x0);
            stack.push(y * w + x1);
        }
        while let Some(c) = stack.pop() {
            if self.mark[c] == generation || self.owner[c] == id {
                continue;
            }
            self.mark[c] = generation;
            let (x, y) = (c % w, c / w);
            if x > x0 { stack.push(c - 1) }
            if x < x1 { stack.push(c + 1) }
            if y > y0 { stack.push(c - w) }
            if y < y1 { stack.push(c + w) }
        }
        let mut caught = Vec::new();
        for y in y0..=y1 {
            for c in y * w + x0..=y * w + x1 {
                if self.mark[c] == generation || self.owner[c] == id {
                    continue;
                }
                if self.trail[c] != 0 {
                    caught.push(self.trail[c] as usize - 1);
                }
                self.set_owner(c, r);
                if player {
                    self.fresh[c] = true;
                    self.fresh_cells.push(c);
                }
                won += 1;
            }
        }
        caught.sort_unstable();
        caught.dedup();
        for other in caught {
            self.cut(other);
        }
        if player {
            self.captures += 1;
            self.last_capture_cells = won;
        }
        self.revision += 1;
    }

    fn fraction(&self, owned: u32) -> f64 {
        owned as f64 / (self.width * self.height) as f64
    }

    fn frame(&self, view_width: u32, view_height: u32) -> TerritoryFrame {
        let player = &self.riders[0];
        let (vw, vh) = (view_width.clamp(1, 1000) as i64, view_height.clamp(1, 1000) as i64);
        let (vx, vy) = (player.x.floor() as i64 - vw / 2, player.y.floor() as i64 - vh / 2);
        let mut cells = vec![0u8; (vw * vh) as usize];
        for row in 0..vh {
            let y = vy + row;
            if !(0..self.height as i64).contains(&y) {
                continue;
            }
            for col in 0..vw {
                let x = vx + col;
                if !(0..self.width as i64).contains(&x) {
                    continue;
                }
                let c = y as usize * self.width + x as usize;
                cells[(row * vw + col) as usize] = match (self.trail[c], self.fresh[c]) {
                    (0, true) => self.owner[c] | cell::FRESH,
                    (0, false) => self.owner[c],
                    (t, _) => t | cell::TRAIL,
                };
            }
        }
        let rank = 1 + self.riders[1..].iter().filter(|r| r.owned > player.owned).count() as u32;
        TerritoryFrame {
            width: self.width as u32,
            height: self.height as u32,
            view_x: vx as i32,
            view_y: vy as i32,
            view_width: vw as u32,
            view_height: vh as u32,
            cells,
            x: player.x,
            y: player.y,
            heading: player.heading,
            speed_mps: player.speed,
            power_watts: player.power,
            owned_fraction: self.fraction(player.owned),
            owned_cells: player.owned,
            rank,
            captures: self.captures,
            last_capture_cells: self.last_capture_cells,
            trail_cuts: self.trail_cuts,
            riders: self.riders[1..]
                .iter()
                .enumerate()
                .map(|(i, r)| TerritoryRider {
                    id: i as u8 + 2,
                    name: BOT_NAMES[i % BOT_COUNT].to_string(),
                    x: r.x,
                    y: r.y,
                    heading: r.heading,
                    speed_mps: r.speed,
                    power_watts: r.power,
                    owned_fraction: self.fraction(r.owned),
                    owned_cells: r.owned,
                })
                .collect(),
            revision: self.revision,
        }
    }

    /// `TPT1`, width and height (u32 LE), the rider count (u8) and each rider's x, y and
    /// heading (f32 LE), then the owner grid as runs: a value byte and a LEB128 length.
    /// Trails aren't kept: they were never ground.
    fn snapshot(&self) -> Vec<u8> {
        let mut out = Vec::new();
        out.extend_from_slice(SNAPSHOT_MAGIC);
        out.extend_from_slice(&(self.width as u32).to_le_bytes());
        out.extend_from_slice(&(self.height as u32).to_le_bytes());
        out.push(self.riders.len() as u8);
        for r in &self.riders {
            for v in [r.x, r.y, r.heading] {
                out.extend_from_slice(&(v as f32).to_le_bytes());
            }
        }
        let mut i = 0;
        while i < self.owner.len() {
            let value = self.owner[i];
            let mut run = 1usize;
            while i + run < self.owner.len() && self.owner[i + run] == value {
                run += 1;
            }
            out.push(value);
            let mut n = run;
            loop {
                let byte = (n & 0x7F) as u8;
                n >>= 7;
                if n == 0 {
                    out.push(byte);
                    break;
                }
                out.push(byte | 0x80);
            }
            i += run;
        }
        out
    }

    fn restore(bytes: &[u8]) -> Result<Self, TerritoryError> {
        let bad = |why: &str| TerritoryError::Invalid(format!("Not a Territory board: {why}"));
        let mut at = 0usize;
        let mut take = |n: usize| -> Result<&[u8], TerritoryError> {
            let slice = bytes.get(at..at + n).ok_or_else(|| bad("it ends early"))?;
            at += n;
            Ok(slice)
        };
        if take(4)? != SNAPSHOT_MAGIC {
            return Err(bad("unknown format"));
        }
        let u32_at = |s: &[u8]| u32::from_le_bytes(s.try_into().unwrap()) as usize;
        let (width, height) = (u32_at(take(4)?), u32_at(take(4)?));
        if !(START_SIZE as usize + 2..=4096).contains(&width) || !(START_SIZE as usize + 2..=4096).contains(&height) {
            return Err(bad("size out of range"));
        }
        let count = take(1)?[0] as usize;
        if count == 0 || count > 15 {
            return Err(bad("rider count out of range"));
        }
        let mut places = Vec::new();
        for _ in 0..count {
            let mut v = [0.0; 3];
            for value in &mut v {
                *value = f64::from(f32::from_le_bytes(take(4)?.try_into().unwrap()));
            }
            places.push(v);
        }
        let mut owner = Vec::with_capacity(width * height);
        while owner.len() < width * height {
            let value = take(1)?[0];
            let (mut run, mut shift) = (0usize, 0);
            loop {
                let byte = take(1)?[0];
                run |= ((byte & 0x7F) as usize) << shift;
                if byte & 0x80 == 0 {
                    break;
                }
                shift += 7;
                if shift > 28 {
                    return Err(bad("a run is too long"));
                }
            }
            if value as usize > count || owner.len() + run > width * height {
                return Err(bad("the grid doesn't fit"));
            }
            owner.extend(std::iter::repeat_n(value, run));
        }

        let mut game = Game::empty(width, height);
        for (i, &[x, y, heading]) in places.iter().enumerate().take(BOT_COUNT + 1) {
            let (x, y) = if x.is_finite() && y.is_finite() { game.clamp_point(x, y) } else { game.clamp_point(0.0, 0.0) };
            let bot = (i > 0).then(|| Bot { watts: BOT_WATTS[i - 1], phase: i as f64 * 1.7 });
            let rider = game.rider_at(x, y, if heading.is_finite() { heading } else { 0.0 }, bot);
            game.riders.push(rider);
        }
        for (c, &value) in owner.iter().enumerate() {
            if value != 0 && (value as usize) <= game.riders.len() {
                game.set_owner(c, value as usize - 1);
            }
        }
        game.add_bots();
        if game.riders[0].owned == 0 {
            game.plant(0, true);
        }
        game.revision = 0;
        Ok(game)
    }
}

/// One board: the player and the bots.
#[derive(Debug, uniffi::Object)]
pub struct TerritoryGame {
    game: Mutex<Game>,
}

#[uniffi::export]
impl TerritoryGame {
    #[uniffi::constructor]
    pub fn new(width: u32, height: u32) -> Self {
        Self { game: Mutex::new(Game::new(width as usize, height as usize)) }
    }

    /// Advances every rider to `input.now` and returns the board around the player.
    pub fn step(&self, input: TerritoryInput) -> TerritoryFrame {
        let mut game = self.game.lock().unwrap();
        game.step(&input);
        game.frame(input.view_width, input.view_height)
    }

    /// The board as bytes to keep: who owns which ground and where everyone is.
    pub fn snapshot(&self) -> Vec<u8> {
        self.game.lock().unwrap().snapshot()
    }

    /// Replaces the board with a saved one; the board is unchanged if the bytes aren't one.
    pub fn load(&self, snapshot: Vec<u8>) -> Result<(), TerritoryError> {
        let next = Game::restore(&snapshot)?;
        *self.game.lock().unwrap() = next;
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const WATTS: f64 = 200.0;
    const VIEW: u32 = 60;

    fn input(now: f64, power_watts: f64, steer: i8) -> TerritoryInput {
        TerritoryInput { now, power_watts, steer, autopilot: false, view_width: VIEW, view_height: VIEW }
    }

    /// Rides for `seconds` in 0.1 s steps, from `*now`.
    fn ride(game: &TerritoryGame, now: &mut f64, seconds: f64, steer: i8) -> TerritoryFrame {
        let mut frame = game.step(input(*now, WATTS, steer));
        for _ in 0..(seconds * 10.0).round() as usize {
            *now += 0.1;
            frame = game.step(input(*now, WATTS, steer));
        }
        frame
    }

    fn count(frame: &TerritoryFrame, f: impl Fn(u8) -> bool) -> usize {
        frame.cells.iter().filter(|&&c| f(c)).count()
    }

    fn player_ground(c: u8) -> bool {
        c & cell::TRAIL == 0 && c & cell::OWNER_MASK == cell::PLAYER
    }

    fn player_trail(c: u8) -> bool {
        c == cell::TRAIL | cell::PLAYER
    }

    /// The player's cells across the whole board, for checks the view can't see.
    fn player_owned(game: &TerritoryGame) -> u32 {
        game.game.lock().unwrap().riders[0].owned
    }

    /// A board with the bots parked far off, so tests of the player's own riding aren't
    /// disturbed by them.
    fn alone(size: u32) -> TerritoryGame {
        let game = TerritoryGame::new(size, size);
        {
            let mut g = game.game.lock().unwrap();
            for r in 1..g.riders.len() {
                g.riders[r].bot.as_mut().unwrap().watts = 0.0;
            }
        }
        game
    }

    #[test]
    fn starts_on_a_small_square_and_holds_without_power() {
        let game = alone(200);
        let frame = game.step(input(0.0, 0.0, 0));
        assert_eq!(count(&frame, player_ground), 49);
        assert_eq!(player_owned(&game), 49);
        assert_eq!(frame.owned_cells, 49);
        assert_eq!(frame.riders.iter().map(|r| r.name.as_str()).collect::<Vec<_>>(), BOT_NAMES);
        let later = game.step(input(1.0, 0.0, 1));
        assert_eq!((later.x, later.y), (frame.x, frame.y), "no power, no movement");
        assert!(later.heading > 0.0, "steering still turns in place");
        assert_eq!(later.speed_mps, 0.0);
    }

    #[test]
    fn speed_and_power_come_back_in_the_frame() {
        let game = alone(200);
        let mut now = 0.0;
        let frame = ride(&game, &mut now, 1.0, 0);
        assert_eq!(frame.power_watts, WATTS);
        assert!((frame.speed_mps - virtual_speed_mps(WATTS)).abs() < 1e-9);
    }

    #[test]
    fn the_frame_is_a_window_around_the_player() {
        let game = alone(2000);
        let frame = game.step(input(0.0, 0.0, 0));
        assert_eq!((frame.width, frame.height), (2000, 2000));
        assert_eq!(frame.cells.len(), (VIEW * VIEW) as usize);
        assert_eq!((frame.view_x, frame.view_y), (1000 - 30, 1000 - 30));
    }

    #[test]
    fn leaving_home_lays_a_trail() {
        let game = alone(200);
        let mut now = 0.0;
        let frame = ride(&game, &mut now, 3.0, 0);
        assert!(frame.x > 103.0, "rode east: {}", frame.x);
        assert!(count(&frame, player_trail) > 5);
        assert_eq!(frame.captures, 0);
    }

    #[test]
    fn a_loop_back_home_captures_the_enclosed_area() {
        let game = alone(200);
        let mut now = 0.0;
        let before = game.step(input(now, 0.0, 0)).revision;
        ride(&game, &mut now, 2.0, 0);
        // Past a half-turn to the right, so the way back angles up into home ground.
        ride(&game, &mut now, 1.8, 1);
        let frame = ride(&game, &mut now, 4.0, 0);
        assert_eq!(frame.captures, 1, "ended at ({}, {})", frame.x, frame.y);
        assert!(frame.last_capture_cells > 30, "won {}", frame.last_capture_cells);
        assert_eq!(count(&frame, |c| c & cell::FRESH != 0) as u32, frame.last_capture_cells);
        assert_eq!(player_owned(&game), 49 + frame.last_capture_cells);
        assert!(frame.revision > before);
    }

    #[test]
    fn a_full_circle_away_from_home_captures_its_inside() {
        let game = alone(200);
        let mut now = 0.0;
        ride(&game, &mut now, 3.0, 0);
        // Three seconds of steering is a full turn and then some: the circle closes on
        // its own trail.
        let frame = ride(&game, &mut now, 3.4, 1);
        assert!(frame.captures >= 1);
        assert!(player_owned(&game) > 49 + 15);
    }

    #[test]
    fn the_edge_is_a_wall() {
        let game = alone(20);
        let mut now = 0.0;
        let frame = ride(&game, &mut now, 10.0, 0);
        assert!((0.0..20.0).contains(&frame.x) && (0.0..20.0).contains(&frame.y));
    }

    /// The loop of `a_loop_back_home_captures_the_enclosed_area`.
    fn ride_a_loop(game: &TerritoryGame) {
        let mut now = 0.0;
        ride(game, &mut now, 2.0, 0);
        ride(game, &mut now, 1.8, 1);
        ride(game, &mut now, 4.0, 0);
    }

    #[test]
    fn capturing_takes_ground_from_others() {
        // Where the loop captures on an empty board…
        let clean = alone(200);
        ride_a_loop(&clean);
        let won: Vec<usize> = clean.game.lock().unwrap().fresh_cells.clone();
        assert!(won.len() > 30);

        // …is a bot's ground on this one.
        let game = alone(200);
        let bot_before = {
            let mut g = game.game.lock().unwrap();
            for &c in &won {
                g.set_owner(c, 1);
            }
            g.riders[1].owned
        };
        ride_a_loop(&game);
        let g = game.game.lock().unwrap();
        assert_eq!(g.riders[1].owned, bot_before - won.len() as u32);
        assert!(won.iter().all(|&c| g.owner[c] == cell::PLAYER));
    }

    #[test]
    fn riding_over_a_trail_cuts_it() {
        let game = alone(200);
        let mut now = 0.0;
        ride(&game, &mut now, 3.0, 0);
        let c = {
            let g = game.game.lock().unwrap();
            assert!(!g.riders[0].trail.is_empty());
            g.riders[0].trail[2]
        };
        let frame = {
            let mut g = game.game.lock().unwrap();
            g.enter(1, c);
            g.frame(VIEW, VIEW)
        };
        assert_eq!(frame.trail_cuts, 1);
        assert_eq!(count(&frame, player_trail), 0);
    }

    #[test]
    fn bots_ride_and_capture() {
        let game = TerritoryGame::new(400, 400);
        let mut now = 0.0;
        let start: Vec<f64> = game.step(input(now, 0.0, 0)).riders.iter().map(|r| r.owned_fraction).collect();
        let mut frame = game.step(input(now, 0.0, 0));
        for _ in 0..3000 {
            now += 0.1;
            frame = game.step(input(now, 0.0, 0));
        }
        assert_eq!(frame.riders.len(), BOT_COUNT);
        assert!(frame.riders.iter().all(|r| r.speed_mps > 0.0));
        let grew = frame.riders.iter().zip(&start).filter(|(r, &s)| r.owned_fraction > s).count();
        assert!(grew >= 3, "{:?} → {:?}", start, frame.riders.iter().map(|r| r.owned_fraction).collect::<Vec<_>>());
        for r in &frame.riders {
            assert!((r.x - frame.x).hypot(r.y - frame.y) <= BOT_LEASH_CELLS + 1.0);
        }
    }

    #[test]
    fn bots_left_behind_start_again_near_the_player() {
        let game = TerritoryGame::new(2000, 2000);
        {
            let mut g = game.game.lock().unwrap();
            g.riders[0].x = 100.0;
            g.riders[0].y = 100.0;
        }
        let frame = game.step(input(0.0, 0.0, 0));
        for r in &frame.riders {
            assert!((r.x - 100.0).hypot(r.y - 100.0) <= BOT_SPAWN_CELLS.1 + 1.0, "bot at ({}, {})", r.x, r.y);
        }
    }

    #[test]
    fn autopilot_rides_loops_that_capture() {
        let game = alone(400);
        let mut now = 0.0;
        let mut frame = game.step(input(now, WATTS, 0));
        let mut headings = Vec::new();
        for _ in 0..1200 {
            now += 0.1;
            frame = game.step(TerritoryInput { autopilot: true, ..input(now, WATTS, 0) });
            headings.push(frame.heading);
        }
        assert!(frame.captures >= 2, "{} captures", frame.captures);
        assert!(player_owned(&game) > 49 + 100, "owns {}", player_owned(&game));
        let spread = headings.iter().fold((f64::MAX, f64::MIN), |(lo, hi), &h| (lo.min(h), hi.max(h)));
        assert!(spread.1 - spread.0 > PI, "it turned");
    }

    #[test]
    fn steering_overrides_autopilot() {
        let game = alone(400);
        let mut now = 0.0;
        let start = game.step(TerritoryInput { autopilot: true, ..input(now, 0.0, 0) }).heading;
        now += 0.5;
        let frame = game.step(TerritoryInput { autopilot: true, ..input(now, 0.0, 1) });
        assert!((frame.heading - start - TURN_RATE * 0.25).abs() < 1e-9, "a held key turns at the usual rate");
    }

    #[test]
    fn a_snapshot_loads_back_the_same_board() {
        let game = TerritoryGame::new(2000, 2000);
        let mut now = 0.0;
        ride(&game, &mut now, 2.0, 0);
        ride(&game, &mut now, 1.8, 1);
        let before = ride(&game, &mut now, 4.0, 0);
        let owned = player_owned(&game);
        let bytes = game.snapshot();
        assert!(bytes.len() < 20_000, "{} bytes", bytes.len());

        let other = TerritoryGame::new(50, 50);
        other.load(bytes).unwrap();
        let after = other.step(input(0.0, 0.0, 0));
        assert_eq!((after.width, after.height), (2000, 2000));
        assert_eq!(player_owned(&other), owned);
        assert!((after.x - before.x).abs() < 1e-3 && (after.y - before.y).abs() < 1e-3);
        assert_eq!(after.riders.len(), BOT_COUNT);
        assert_eq!(count(&after, player_trail), 0, "trails aren't kept");
    }

    #[test]
    fn a_bad_snapshot_is_refused_and_changes_nothing() {
        let game = alone(200);
        assert!(game.load(b"nope".to_vec()).is_err());
        let mut bytes = game.snapshot();
        bytes.truncate(bytes.len() - 1);
        assert!(game.load(bytes).is_err());
        assert_eq!(player_owned(&game), 49);
    }
}
