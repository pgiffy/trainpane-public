# Structured workouts

Status: implemented. Kept as the rationale record; the user-facing format reference is in
`README.md`.

## Goal

Load a JSON workout, drive a bike session by power (optionally holding it with ERG)
or a run session by pace, and show the current target in a panel that obeys the same
engine-time rule as the Engine pane: if the athlete stops, the plan stops.

## 1. File format

One format, discriminated by `sport`. Durations are in seconds of **engine time**.

```json
{
  "version": 1,
  "name": "Sweet spot 3x12",
  "sport": "bike",
  "steps": [
    { "name": "Warmup",   "seconds": 600, "watts": 140, "toWatts": 200 },
    { "repeat": 3, "steps": [
      { "name": "SS",      "seconds": 720, "watts": 245 },
      { "name": "Recover", "seconds": 300, "watts": 130, "erg": false }
    ]},
    { "name": "Cooldown", "seconds": 300, "watts": 120 }
  ]
}
```

```json
{
  "version": 1,
  "name": "Progression 5 mi",
  "sport": "run",
  "steps": [
    { "name": "Easy",  "seconds": 900, "pace": "9:30" },
    { "name": "Build", "seconds": 900, "pace": "9:00", "toPace": "7:45" },
    { "name": "Float", "seconds": 300, "pace": "10:00" }
  ]
}
```

Rules:

- `sport`: `"bike"` | `"run"`. Sets `WorkoutMode` — starting a plan starts the workout.
- Bike step: `watts` (integer). Add `toWatts` to make it a linear ramp from `watts` to
  `toWatts` across the step. Steady is a ramp with equal endpoints; one code path.
- Run step: `pace` as `"m:ss"` per mile, optional `toPace` for a ramp. Ramps interpolate
  in **speed**, not in pace, so a pace ramp is linear on the treadmill belt.
- `erg`: bike plans hold ERG by default — the field is optional and only needed to opt
  out, either for the whole plan (top-level `"erg": false`) or for one step inside an
  otherwise-ERG plan (`"erg": false` on that step, a free-ride block like `Recover`
  above). Ignored for runs.
- `repeat`: one level of nesting only, flattened at load into plain steps. Blocks nested
  deeper are a validation error, not a silent flatten.
- `name` is optional per step; the panel falls back to `STEP 3/8`.
- A bike step with `"erg": false` may leave out `watts`: it is ridden by feel (`open` in
  `PlanStep`), has no target, and the panel shows `FEEL`.
- `miles`: a run step may give its length as a distance instead of `seconds` (one or the
  other, never both), and a plan can mix the two. The step ends once the workout's
  distance has grown by that much since the step began; a `toPace` ramp interpolates speed
  over the distance. Its `duration` is estimated from its pace (`∫ dx / v(x)`), for the
  chart and the time left overall. Added after v1 without a version bump: older files are
  unaffected.
- `meters`: the same as `miles`, in metres (a step takes one of `seconds`, `miles` and
  `meters`), for track reps like 400 m. `PlanStep.in_meters` tells the apps to show the step
  and its countdown in metres. Added 2026-11-03, also without a version bump.
- `untilMiles`: a run step that lasts until the workout's total distance reaches a mark, in
  place of a length. Its length is only known when it begins: `PlanStep::from_start` sizes it
  from where the workout is then (9 mi mark, 6.4 mi covered → 2.6 mi), and a mark already
  passed makes it zero-length, which the cursor skips without taking any time. Until then
  `distance_meters`/`duration` are estimates from the steps before it, timed ones at their
  pace. `PlanStep.until_meters` lets the apps list it as `to 9 mi`. Added 2026-11-17, without
  a version bump.
- `hideClock`: `true` keeps the clock out of sight until the plan is done, for an athlete
  who would rather not watch it count down. `WorkoutPlan::hide_clock()` → the snapshot's
  `planHideClock`; the Plan pane drops its step clock (time or distance left) and step
  progress bar, and the Elapsed pane its step clock, time left overall and overall bar.
  The step's name, ordinal, target and next target stay. A **SHOW** key in the Plan pane's
  title bar brings it all back while it's held (press-and-hold, not a toggle; the held
  state lives in the view, not the store, and resets whenever a plan starts or ends). Any
  JSON boolean; default `false`. Added 2026-11-23, without a version bump.
- `ftpTest`: `"ramp"` | `"twentyMinute"`, bike plans only. Marks the plan as an FTP test;
  the recording then estimates FTP when it ends: 75% of the best 1-minute power for a
  ramp, 95% of the best 20 minutes otherwise (`WorkoutRecording::ftp_estimate`). The two
  built-in tests are `core/plans/*.json`. A ramp test doesn't wait for Stop: past its first
  step, 2 seconds at 0 W (or the last step running out) opens a sheet with the FTP and a
  choice to stop or keep riding (`RampTestWatch`). The latest result stays in the FTP panel
  until the app quits.

Deliberately **not** in v1, to keep the format small: targets as FTP percentages (`ftp` + `pct`),
cadence targets, heart-rate targets. (`.zwo` files came later as a second format, below.) (Distance-based run steps came later:
`miles` above.) All are additive
later — `version` exists so old files keep loading.

### Zwift `.zwo` files

Added 2026-11-12. The library lists `.zwo` files beside `.json` ones, and **Open…** takes
either. `WorkoutPlan::from_zwo` translates the file into the same steps a JSON plan makes,
so validation, the cursor and ERG behave identically. Bike files only (`<sportType>run`
is rejected). Power in a `.zwo` is a fraction of FTP, turned into watts with the FTP in
the Workout popover (`ftpWatts` in the app's settings), which an FTP test fills in, and,
signed in on a new computer, the account's last test. A file that sets power won't start
without one.

| `.zwo` element | Becomes |
|---|---|
| `SteadyState` (`SolidState`) | a step at `Power` (or `PowerLow`) |
| `Warmup`, `Cooldown`, `Ramp` | a ramp from `PowerLow` to `PowerHigh` (a cool-down's `PowerLow` is the higher) |
| `IntervalsT` | a `repeat` block of an On step (`OnPower` / `PowerOnLow`) and an Off step |
| `FreeRide`, `MaxEffort` | a step ridden by feel (`"erg": false`, no target) |
| `textevent` | ignored |

Anything else in `<workout>` rejects the file, naming the element. Cadence attributes are
ignored. The workout creator doesn't open `.zwo` files: they ride, but aren't edited.

### Validation

Loading is all-or-nothing; a partial plan is never started. Rejected: missing/unknown
`sport`, empty `steps`, `seconds <= 0`, `watts` outside `0…2000`, pace not `m:ss`, pace
slower than 30:00 or faster than 3:00, nested `repeat`, `repeat <= 0`. The error string
goes to the Workout popover status line.

## 2. Time base — the important part

The plan cursor is a **pure function of `snapshot.workoutEngineElapsed`**, not of wall
clock and not of its own timer:

```
cursor(engineSeconds) -> (stepIndex, secondsIntoStep, target, secondsLeftInStep)
```

`tickWorkout()` already accumulates engine seconds at 2 Hz and only when
`engineIsRunning(at:)` is true (fresh telemetry within 3 s **and** non-zero pace/power).
Deriving the plan from that value gives the requested behavior for free:

- Treadmill parked, rider coasting, sensor dropped → engine holds → plan position holds.
- No second clock to drift out of sync with the Engine pane.
- Resume picks up mid-step exactly where it paused.

Cumulative step boundaries were precomputed at load, so the lookup was a binary search
over a small array, evaluated once per tick.

**Distance steps** changed this. The cursor is now `cursor(engineSeconds, distanceMeters)`:
a timed step ends by engine time and a distance step by distance, so in a plan with both
the next step's start is only known when the workout reaches it. `WorkoutPlan` records
where each step began (both measures) as the workout crosses it; asked about an earlier
moment (a new workout with the same plan) it forgets the later starts. Both inputs only
grow while the athlete works, so the parking behaviour below is unchanged.

**Plans picked up mid-workout.** `WorkoutPlan.begin(engineSeconds, distanceMeters)` seeds
the first step's start at the workout's current totals, so a plan started from **Stop ▾**
during a free ride (or in place of another plan) runs from its first step while the
cursor keeps taking the workout's own totals. An `untilMiles` mark is therefore still the
workout's distance. Every plan start calls it, with zeros at a workout's start.

## 3. Swift shape

> Since moved to the Rust core: the format, validation, cursor and `PlanErgDriver` are in
> `core/src/plan.rs` and its tests replace `PlanTests.swift`; only `PlanLibrary` (where the
> files live) remains in Swift, in `apps/macos/PlanLibrary.swift`. See `docs/architecture.md`.
> The section below is the original design record.

New file `swift/WorkoutPlan.swift`, sibling to `WorkoutPush.swift`:

- `struct WorkoutPlan` — decoded from the file by `init(json:)`, which flattens `repeat`
  and validates; the private `RawPlan`/`RawStep` are the on-disk shape.
- `struct PlanStep` — resolved and flat: `name`, `duration`, `startValue`, `endValue`
  (watts or m/s), `erg`, `cumulativeStart`.
- `struct PlanCursor` — `stepIndex`, `stepCount`, `step`, `elapsedInStep`,
  `remainingInStep`, `fractionThroughStep`, `target`, `nextTarget`, `finished`.
- `func cursor(atEngineSeconds:) -> PlanCursor` — pure, no state, unit-testable.
- `struct PlanLibrary` — lists `~/.config/trainpane/workouts/*.json`, same config
  directory the push endpoint already uses, and loads one on demand.

`SensorStore` gains `@Published var plan: WorkoutPlan?`, cleared by `stopWorkout()`, and
`SensorSnapshot` gains the display fields the panel needs (`planActive`, `planName`,
`planStepName`, `planStepIndex`, `planStepCount`, `planTarget`, `planNextTarget`,
`planRemaining`, `planStepFraction`, `planFinished`) so the panel stays a pure render of
the snapshot, matching every existing panel.

`startWorkout(_ mode:)` gets a sibling `startWorkout(plan:)` that sets mode from
`sport`, and for an ERG bike plan sends `encode_request_control()` once at start.

## 4. ERG driving

The decision of what to write is `PlanErgDriver` in `swift/WorkoutPlan.swift` — a pure
state machine returning `.none`, `.setTarget(watts)` or `.release(reason)`. `SensorStore`
performs the action. Keeping it out of the store is what makes the quantization, the rate
limit and the release rules testable without BLE; that is the only reason it is a separate
type.

- Writes only when `sport == bike`, `engineRunning`, and the step is effectively ERG:
  its own `erg` flag, unless the ERG panel's manual toggle overrides it — an override
  wins either way, off pauses even a step the plan wants held, on forces a hold even
  through a step marked `erg: false`. Engine held → no writes; the trainer keeps its
  last target while the rider is stopped.
- Target is quantized to **5 W**, and inside a step a write needs both a changed value and
  5 s since the last one. A step boundary always writes immediately. Without this a
  ten-minute ramp would write the control point 1200 times at the 2 Hz tick rate; measured
  on a 100→200 W ten-minute ramp it is 21 writes.
- A free-ride step (or a manual pause) → one `encode_stop()` so the trainer leaves
  ERG. Control is still held, so no re-request is needed on the way out.
- Plan completion → `encode_stop()`, releasing ERG regardless of any manual
  override. The workout itself keeps running (a cool-down still records); the pane shows
  `DONE`.
- `SensorStore` skips the Stop when there is nothing to write to: a dropped link has
  already cleared the control point, and overwriting a disconnect message with ERG state
  is noise.
- If the control point is unavailable or the trainer refuses control, the plan still runs
  as a display-only target list and `ergStatus` says so. A plan never blocks on hardware.

**Manual override.** The ERG panel always shows an ◉ ON / ○ OFF toggle, whether or not a
plan is driving it. With no plan it drives the control point directly. With a plan running
it instead sets `PlanErgDriver`'s `manualOverride`, so the tap takes effect immediately —
pausing mid-step, or forcing a hold through a free-ride block — without the next 2 Hz tick
fighting back. The override sticks until toggled again or the workout stops.

Runs are **display only**. FTMS has a treadmill target-speed opcode, but nothing in the
current control path implements or tests it, and silently driving a treadmill belt is not
something to ship untested. Called out explicitly rather than half-built.

## 5. The panel

New `PanelID.plan` (glyph `▦`, tint `Theme.amber`), placed in `LayoutStore.defaults` near
the Engine pane. It is an ordinary `PanelTile`, so move/scale/minimize/overlay/persistence
all come for free, and `panelContent` returns `nil` when no plan is loaded — the pane
appears with the plan and disappears with it, exactly like Engine and Elapsed today.

The tile renders `title / value / unit`. The plan needs two more things, so `PanelContent`
gains `var detail: String = ""` (a 9 pt line under the value) and `var progress: Double?`
(a 3 px lit bar along the bottom edge). Both are drawn only when set, so no existing panel
changes:

```
┌ ▦ SS · 3/8 ─────────────┐
│  245 W                  │
│  2:31 LEFT · NEXT 130 W │
└─────────────────────────┘
```

Run variant shows `8:30 /MI` with the same step/remaining detail line. A 3 px lit bar
along the bottom edge shows fraction-through-step. `HOLD` replaces the remaining time in
the detail line while the engine is held, so the pane visibly parks rather than looking
frozen.

## 6. Loading UX

The **Workout ▾** popover keeps `Run` and `Ride` (unplanned, exactly as today) and gains a
list of plans found in `~/.config/trainpane/workouts/`, plus **Open…**
(`NSOpenPanel`, `.json`). Clicking one starts the workout with that plan. Invalid file →
the popover stays open with the validation error.

During a workout the key is **Stop ▾** instead: **Finish workout** (the old Stop),
**End plan · Free ride** while a plan runs (`endPlan()`: ERG released, recording kept), and
the same plan list for starting or switching plans. Only plans for the workout's sport
are listed; a file for the other sport is refused when picked. A switch keeps an FTP
test's result unless the new plan is itself a test.

## 7. Push payload

Unchanged in v1. The ingest contract is shared with the site backend, so adding
`planName` / per-sample target watts is a separate, coordinated change. Flagging it here
as the obvious follow-up rather than smuggling it in.

## 8. Verification

- `make test-plan` builds `swift/WorkoutPlan.swift` + `swift/PlanTests.swift` — no app, no
  frameworks, no hardware — and runs 76 checks: repeat flattening, cumulative boundaries,
  cursor at `t=0`, at an exact step edge, at a ramp midpoint and past the end, pace→speed
  conversion, speed-space ramps, 20 validation rejections, and the driver's write
  cadence, engine-hold silence, releases and run no-op. `make test` runs it alongside the
  Rust decoder tests.
- Pane rendering was checked by rendering the real `PanelTile` offscreen with
  `ImageRenderer` for the ride, hold and run variants. GUI click-through could not be
  automated on this machine: both Accessibility and Screen Recording are denied to
  `osascript`/`screencapture`.

## 9. Files touched

| File | Change |
| --- | --- |
| `swift/WorkoutPlan.swift` | new — format, validation, cursor, `PlanErgDriver`, library |
| `swift/PlanTests.swift` | new — cursor, format and driver tests |
| `swift/SensorStore.swift`, `swift/PanelContent.swift`, `swift/ContentView.swift` | plan fields in `SensorSnapshot` and the plan update/ERG application in `tickWorkout`; `PanelContent.detail`/`progress` and the plan case of `panelContent`; the plan library in the Workout popover (originally all in the since-split `KickrRunSample.swift`) |
| `Makefile` | new source in the app build; `test-plan` target, run by `test` |
| `examples/workouts/` | new — a bike plan and a run plan |
| `README.md`, `docs/architecture.md` | the format, the engine-time rule and the ERG-follow behavior |
