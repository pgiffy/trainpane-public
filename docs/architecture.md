# Architecture decision

## Decision

Build the sample as a native macOS SwiftUI app around a Rust core that holds everything platform-independent, reached through UniFFI-generated bindings.

- Swift owns the macOS lifecycle, UI, CoreBluetooth central/peripheral delegates, permissions, scanning, notification subscriptions, the session log file and the HTTP push.
- Rust owns packet decoding and control-point commands, workout plans and ERG decisions, distance tracking, workout recording and the push payload, the device filter, and log forwarding.
- The first BLE profiles are Fitness Machine Service treadmill data (`0x1826`/`0x2ACD`), Cycling Power (`0x1818`/`0x2A63`), and Cycling Speed and Cadence (`0x1816`/`0x2A5B`).
- Telemetry is read-only. The one exception is minimal ERG control: the app may write the FTMS Fitness Machine Control Point (`0x2AD9`) to request control and set a target power.

## Why

CoreBluetooth is the most reliable macOS integration point, while Rust gives the app logic a small, testable core that a Windows (and later iOS) app reuses instead of rewriting. Keeping the platform lifecycle in Swift avoids forcing Rust to bridge every CoreBluetooth delegate and permission behavior; each platform app is a Bluetooth layer and a UI over the same core.

## Core boundary

- **Bindings are generated, never hand-written.** `make bindings` builds the library and runs `core/uniffi-bindgen` (UniFFI in library mode) to write `target/uniffi/trainpane.swift` plus its C header; `make build` always does this first. A Rust signature change therefore either regenerates matching Swift or fails to compile — there is no header to forget.
- **UniFFI is pinned to 0.31**, the version [uniffi-bindgen-cs](https://github.com/NordSecurity/uniffi-bindgen-cs) v0.11.0 targets, so C# bindings for a Windows app come from the same interface: `uniffi-bindgen-cs --library trainpane.dll` (the Windows app does this on every build; see `apps/windows/uniffi.toml` for why the DLL ships as `trainpane_core.dll`). The crate builds `staticlib` (macOS/iOS), `cdylib` (Windows, and what bindgen reads) and `rlib` (tests).
- **Time is passed in.** The core never reads a clock: ERG rate limiting and distance integration take a monotonic `now` in seconds, and a recording takes its start instant and UTC offset, so every rule is deterministic under test.
- **Logging goes out through a sink.** The app registers a `LogSink` (`set_log_sink`); every `log::` call in the core and any panic is forwarded to it. On macOS that is `SessionLog`, so core events and app events share one file in order. Repeated packet rejections are throttled to one line per 10 s.

## Scope and known limits

- The KICKR RUN is expected to expose FTMS treadmill data and may not expose cycling power/cadence services. Cycling fields are included so the sample can consume a compatible cycling sensor or trainer when present.
- Discovery is restricted to KICKR RUN, KICKR CORE, and COROS peripherals by name; production code should match the appropriate advertised services as well and support multiple connections.
- FTMS packet layouts are flag-driven; the decoder covers the fields needed by this sample and should be expanded before treating it as a complete FTMS implementation.
- A sensor may reject a second BLE connection while Zwift is connected. The sample does not bypass that limitation.

## Movable panels

Every panel the athlete can drag, resize, or minimize goes through one container,
`MovablePanel` in `apps/macos/MovablePanel.swift`. It owns the generic box behaviour — move,
anchored resize (handles in customize mode plus an always-on corner grip for free-floating
panels), minimize, close, the customize outline, transparent-overlay legibility, and
reporting its on-screen frame through `PanelFrameKey` so overlay click-through knows where
the interactive boxes are.

- Geometry is a `PanelState` (normalized center, per-axis scale, minimized) supplied as a
  `Binding`, so the owner decides persistence: telemetry panels bind into `LayoutStore`,
  the Race Day panel into `RaceCountdownStore`. Positions are normalized to the shared
  panel canvas, so every movable panel lives in one coordinate space and one hit-test path.
- Content is injected. Text panels reuse `PanelReadout` (value / unit / detail / progress);
  a `PanelConfig` describes the chrome (title, glyph, tint, capabilities, optional toggle).
  Panels that need a custom interior — the web browser — supply their own view instead.
- Every movable panel now uses `MovablePanel`: the telemetry tiles, Race Day, Whiteboard,
  and Web Page. Telemetry and Race Day persist their geometry; Whiteboard's is ephemeral
  scratch state; Web Page persists alongside its URL.

## Structured workouts

JSON plans (`docs/workout-plans.md` for the format and the rationale) are decoded in
`core/src/plan.rs` into a flat step list with `repeat` blocks expanded and both
ramp endpoints resolved into the driven unit — watts for a bike, metres per second for a
run.

- Plan position is a pure function of engine time (`WorkoutPlan::cursor(engine_seconds)`),
  evaluated on the existing 2 Hz workout tick. There is no second clock, so the plan pane
  parks and resumes with the Engine pane by construction rather than by agreement.
- Engine time runs on the mode's movement signal (pace, power, or heart rate for a mock
  swim). When nothing has sent that signal for 10 s, the workout has no movement sensor
  and the clock goes manual: the Elapsed and Engine panes show a START/PAUSE key, and that
  key alone decides whether engine time (and so the plan, ERG and the recording) runs. A
  sensor that turns up takes over from the key; one that goes quiet hands back to it, held.
- What the plan writes to the trainer is decided by `PlanErgDriver` in the core, which is
  free of any Bluetooth API: it returns "set this target", "release", or nothing, and `SensorStore`
  performs it. The quantization (5 W), the write rate limit (5 s, bypassed at a step
  boundary) and the release rules are therefore testable without hardware — `make test`
  runs them.
- Run plans are display only. FTMS defines a treadmill target-speed opcode, but this app
  neither implements nor tests it, and driving a belt on an untested path is not a
  trade worth making for a sample.
- The ingest contract with the site is unchanged: a plan does not add fields to the
  pushed payload.

## TrainPane account and upload

Signed in, the app pushes to the TrainPane API in `backend/`, which holds each user's
Strava connection and does the upload. See [backend/README.md](../backend/README.md).

```text
TrainPane (macOS) — AccountStore (apps/macos/Account.swift)
  ├── Authgear: authorization code + PKCE in ASWebAuthenticationSession
  │     refresh token in the Keychain, access token in memory
  └── TrainPane API, Bearer <Authgear access token>
        ├── POST /api/strava/connect → Strava consent → /api/strava/callback → trainpane://strava
        ├── POST /api/workouts  (the same payload JSON as below; idempotent on workout_id)
        └── worker: TCX → POST strava.com/api/v3/uploads → poll → complete
```

- The app is a public OAuth client with no secret, and never holds Strava tokens. The
  API verifies Authgear JWTs and holds the Strava `client_secret` and each user's tokens,
  sealed with AES-256-GCM.
- Authgear's session replaces a separate device token: signing out revokes the refresh
  token, and the user can see and end sessions on Authgear's settings page.
- The legacy route below stays for the personal site while the API is not deployed. The
  Push popover, which opens when a workout ends, uses the account when signed in, else
  `push.json`. Pushing through the account is the confirmation: the API uploads at once.

## Workout push to Strava (legacy, via peter-lee-gifford.com)

A finished workout is recorded in the app, queued on the personal site, and only
pushed to Strava after it is approved there.

```text
TrainPane (macOS)
  └── WorkoutRecording — 1 Hz samples while a workout runs
        └── POST /workout-push/ingest   (Bearer MCP_API_KEY)
              └── peter-lee-gifford.com backend
                    ├── WorkoutPushJob  status=pending_approval
                    ├── /workout-push review page (Workout Queue)
                    └── approve → TCX file → POST strava.com/api/v3/uploads → poll → GET the created activity
```

- The app never talks to Strava and holds no Strava credential; the site owns the
  OAuth token and refresh.
- Ingest is inert by design: it stores and returns. Nothing leaves for Strava
  without an explicit approval, and the approve handler refuses any job that is not
  `pending_approval`, so a workout cannot be pushed twice or after rejection.
- The approve step builds a TCX file from the recorded samples and pushes it through
  Strava's file-upload endpoint (`POST /uploads`, then polling `GET /uploads/:id` for the
  resulting activity), not the manual-activity endpoint. The manual endpoint has no field
  for heart rate or power and cannot carry streams at all — an earlier version of this
  pipeline used it, and heart rate recorded by the app never reached Strava in any form,
  which is also why third-party tools that read from Strava (e.g. intervals.icu's
  Training Load) had nothing to compute from even though the ingest payload always had
  the full sample series.
- `start_date_utc` (added alongside the pre-existing `start_date_local`) is what places
  TCX trackpoints on a real timeline — a naive local wall-clock string has no reliable
  way to become a true UTC instant on the backend without guessing the athlete's
  timezone offset and DST state.
- Endpoint and token come from `~/.config/trainpane/push.json`
  (`{"endpoint": "...", "token": "..."}`), overridable with `TRAINPANE_PUSH_ENDPOINT`
  and `TRAINPANE_PUSH_TOKEN`.
- Samples are decimated to 1200 before sending: a three-hour workout encodes to
  ~126 kb, well inside the site's 500 kb body limit.
- `workout_id` is a UUID the app generates at workout start and passes into
  `WorkoutRecording` (the core has no randomness, as it has no clock). It is the
  idempotency key for ingest and Strava's `external_id`.
- **Save TCX…** writes the same TCX locally through `core/src/tcx.rs`, a port of the
  site's `tcxEncoder.js`, with every sample kept.
