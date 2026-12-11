# TrainPane

A small read-only macOS telemetry app built with SwiftUI, CoreBluetooth, and Rust. It scans for BLE peripherals, subscribes to standard cycling and running measurements, and displays the latest values.

This repo holds everything TrainPane: the macOS app (`apps/macos`), the Windows app (`apps/windows`, see [its README](apps/windows/README.md)), the platform-independent Rust core (`core`) and the TrainPane API that uploads workouts to Strava (`backend`, see [its README](backend/README.md)). Planning docs: [docs/roadmap.md](docs/roadmap.md) (what's next), [docs/platform.md](docs/platform.md) (backend, accounts, Strava, trial and payments), [docs/business.md](docs/business.md) (the LLC, bank and costs) and [docs/marketing.md](docs/marketing.md).

## What it reads

### Running

The app supports the Bluetooth SIG Fitness Machine Service (FTMS):
- Running pace (minutes per mile, derived from treadmill speed)
- Distance: the treadmill's FTMS total distance when it sends one, otherwise calculated from speed; counts from the workout's start while a workout runs and from connecting otherwise (the KICKR RUN's total is its lifetime odometer), and carries on from the workout's total after you stop; shown in miles or km (MI/KM switch in the panel's title bar)
- Incline
- Optional treadmill power
- Optional heart rate when included in the FTMS packet

The KICKR RUN is expected to provide this data through FTMS.

### Cycling

The app also understands:

- Cycling Power Service (`0x1818` / `0x2A63`)
- Cycling Speed and Cadence Service (`0x1816` / `0x2A5B`)

The KICKR RUN is primarily a treadmill and may not advertise cycling power or cadence services. Those decoders are included for compatible cycling sensors or trainers.

### Spin bikes, footpods and other equipment

- FTMS Indoor Bike Data (`0x2AD2`): power, cadence and heart rate from trainers and spin bikes that send them only this way, such as the Schwinn IC4 and Bowflex C6. Its speed is left out, since it would show as running pace.
- Running Speed and Cadence (`0x1814` / `0x2A53`): pace, cadence and distance from footpods such as Stryd and the Zwift RunPod, for running on a treadmill that sends none. While a treadmill's own FTMS data is arriving, a footpod adds only cadence: some treadmills (the KICKR RUN among them) also report as a footpod, on a distance counter of their own, and two counters in one readout would fight.

**Devices ▾** lists any peripheral that advertises one of the services the app reads (Fitness Machine, Cycling Power, Cycling Speed and Cadence, Heart Rate, Running Speed and Cadence, the Zwift controller services), plus known fitness brands matched by name for devices that leave their services out of the advertisement (`core/src/device.rs`). **All devices** lists every named Bluetooth device instead, for equipment the list doesn't know; the app still reads only standard services from it. Bikes with private protocols (Peloton, Echelon, Keiser M3i) and ANT+ aren't supported.

Devices connected when the app last closed connect again on their own at the next launch, as soon as each one is on and in range (the scan keeps running meanwhile, so the list still fills). **Disconnect** forgets a device until it is connected again; a dropped link or quitting the app doesn't.

### Heart rate

The app subscribes to the Bluetooth SIG Heart Rate Service (`0x180D` / `0x2A37`) for standalone heart-rate straps such as the COROS Heart Rate Monitor, Polar H10 or Garmin HRM. Both UINT8 and UINT16 heart-rate value formats are decoded. Heart rate embedded in an FTMS treadmill packet is still shown when present.

### Zwift Ride controls

A Zwift Ride's handlebar controls pair from **Devices** like any sensor: the list offers any peripheral named `Zwift Ride` or advertising the Ride's controller service (`0xFC82`, or the older Zwift custom service). On connect the app subscribes to the controller's notifications and writes `RideOn` to start it talking; each button message is a protobuf decoded by the core (`core/src/zwift.rs`), and every change of held buttons is written to the session log with its bytes. The shifters shift [virtual gears](#virtual-gearing): with both controllers connected, either button on the right one shifts harder and either on the left easier; a lone controller shifts harder with its up button and easier with its down. In the [Territory](#territory) game the left controller's ◀ button and paddle turn left, the right controller's ▶ button and paddle turn right, and **Y** switches autopilot on and off. The protocol is the one documented by [SwiftControl](https://github.com/jonasbark/swiftcontrol); Zwift's newer Ride firmware may refuse it to anything but Zwift.

### Mock swim

**Workout ▾ → Mock swim** records dry-land swim work (pulling on an exercise band) with a heart-rate strap as the only sensor. Engine time counts while the strap reports a non-zero heart rate and holds when it drops off. The workout is pushed as Strava's generic `Workout` type with no distance, so it stays out of real swim pace and distance totals while its heart-rate stream still gives intervals.icu an HR-based training load — give the matching sport in intervals.icu its own LTHR and HR zones for a sensible number. Use a chest strap: arm movement corrupts wrist optical HR.

## Architecture

```text
SwiftUI + CoreBluetooth (macOS shell)
  └── UniFFI-generated Swift bindings (target/uniffi, regenerated every build)
        └── Rust core (core/src)
              ├── decode     BLE packet decoding, FTMS control-point commands
              ├── plan       workout plans, engine-time cursor, ERG decisions
              ├── distance   machine-first distance, counter-reset handling
              ├── recording  1 Hz recording, summary, push payload JSON
              ├── tcx        TCX file export of a recording
              ├── device     which peripherals to offer
    ├── zwift      Zwift Ride controller handshake and button decoding
    ├── gearing    virtual gears: the simulation grade for each gear
    ├── territory  the Territory game's rules
              └── logging    forwards core logs and panics to the app's log sink
```

- **Swift** owns the macOS app lifecycle, UI, Bluetooth permissions, scanning, connections, notification subscriptions, the session log file and the HTTP push.
- **Rust** owns everything that does not depend on the platform, so the Windows app (and later an iOS one) reuses it as-is. The Swift bindings are generated from the library with [UniFFI](https://mozilla.github.io/uniffi-rs/), and the Windows app's C# bindings with [uniffi-bindgen-cs](https://github.com/NordSecurity/uniffi-bindgen-cs), so neither can drift from the Rust interface.
- **C#** (`apps/windows`) is the Windows app: WPF for the UI, WinRT for Bluetooth LE and WebView2 for the web panels, mirroring the Swift app file by file.
- Telemetry is read-only, but the app can enter ERG mode by writing the FTMS Fitness Machine Control Point to set a target power. See [ERG mode](#erg-mode).

The design rationale and known limitations are documented in [`docs/architecture.md`](docs/architecture.md).

## Requirements

- macOS 13 or newer
- Xcode Command Line Tools, including `swiftc`
- Rust toolchain with `cargo` and `rustc`
- A Mac with Bluetooth
- A compatible BLE sensor or trainer

Install Rust with Homebrew:

```sh
brew install rust
```

Or use the official installer:

```sh
curl --proto '=https' --tlsv1.2 -sSf https://sh.rustup.rs | sh
source "$HOME/.cargo/env"
```

Verify the toolchain:

```sh
rustc --version
cargo --version
```

## Build and run

From the project directory:

```sh
make test
make build
open TrainPane.app
```

`make test` runs the Rust core's tests: decoders, plans and ERG decisions, distance, recording and logging. `make build` compiles the Rust library, generates the Swift bindings (`make bindings` on its own), compiles the Swift app against the static library, and assembles `TrainPane.app`. Both the Swift code and the Rust library target macOS 13 (`MIN_MACOS` in the `Makefile`), so the app opens on macOS 13 and later rather than only on the macOS it was built on.

## Releasing to testers

The release job also rebuilds [trainpane.com/changes](https://trainpane.com/changes/), the
What's new page, from the tags (`scripts/changelog.py`). Each release lists the subjects and
bullet points of the commits since the previous tag that touched the apps, core, server or
site. So commit messages are what testers read: write the subject and bullets for them.
**Help → What's New** in both apps opens the page at the running version. The Windows CI
build (`.github/workflows/windows.yml`) also runs on every push to main that touches the
Windows app, the core or the Landscape bridge.

Push a version tag:

```sh
git tag v0.2.0
git push origin v0.2.0
```

`.github/workflows/release.yml` then runs the core's tests, stamps the version into `Info.plist` (the build number is the workflow run), runs `make release` (an optimised universal app for Apple Silicon and Intel), checks both architectures and the macOS 13 minimum, and puts the app in a disk image beside a link to Applications. The app and the disk image are signed with TrainPane LLC's Developer ID Application certificate (hardened runtime, secure timestamp), and the disk image is notarized by Apple and stapled, so Gatekeeper opens the download without a warning. That uses six repository secrets: `MACOS_CERT_P12` (the certificate and its key, base64) and `MACOS_CERT_PASSWORD`, `APPLE_TEAM_ID`, and the App Store Connect API key notarytool signs in with, `ASC_KEY_P8` (base64), `ASC_KEY_ID` and `ASC_ISSUER_ID`. Local builds stay ad hoc signed; `make release SIGN_IDENTITY="Developer ID Application: …"` signs with a certificate in the keychain. In parallel, a Windows job builds `apps/windows` into a self-contained `TrainPane.exe`, which needs no .NET installed (see [its README](apps/windows/README.md)), runs its `--self-test` and packs it with Velopack into an installer and an update feed, with a delta from the previous release (fetched from the feed) so installed apps download only the difference. A last job uploads both to the `trainpane-downloads` bucket on Cloudflare R2 as `Trainpane.dmg` and `Trainpane-Windows-Setup.exe` (the feed the installed Windows app updates from goes in `windows/`), using three more secrets, `R2_ACCOUNT_ID`, `R2_ACCESS_KEY_ID` and `R2_SECRET_ACCESS_KEY`. It commits `web/downloads/latest.json` (version, date, SHA-256 and size of each; the Windows ones under `windows`) to main, and creates a GitHub Release for the tag with both attached. `render.yaml` redirects <https://trainpane.com/downloads/Trainpane.dmg>, `…/Trainpane-Windows-Setup.exe` and `…/windows/*` to the bucket, so those URLs never change (the downloads were committed to the repo until 0.4.29; the self-contained Windows Setup is over GitHub's 100 MB file limit), and the home page's Download section and the tester guide at `/start/` read `latest.json` to show the current version. Testers download from the site, not the GitHub Release. Pull afterwards, since the workflow adds a commit to main.

`make release` needs rustup's Rust with both targets (`rustup target add aarch64-apple-darwin x86_64-apple-darwin`). Homebrew's Rust can't build for Intel, and its standard library is built for its own macOS, which is why `make build` with it warns that objects were built for a newer macOS.

## Session log

Every launch writes a log to `~/Library/Logs/Trainpane/session-<date>_<time>.log` (the newest 20 are kept; Console.app lists the folder too). It records connection state, discovered devices and subscriptions, ERG status, workout start/stop, push results, and — from the Rust core — rejected packets with their bytes and the field that ran out, plan loads and rejections, and ERG targets as a plan writes them. Repeated packet rejections are collapsed to one line per 10 s. The **Log** key saves a copy of the current session's file wherever you choose. The **Feedback** key (also **Help → Send Feedback…**) opens a new email to `feedback@trainpane.com` with a copy of the log attached and the app version, macOS version and connected devices filled in; nothing is sent until you press Send. Without an email app that takes attachments, it leaves the log on the Desktop and opens a plain email asking for it (`Feedback.swift`).

## Using the sample

1. Launch the app.
2. Grant Bluetooth access when macOS prompts.
3. Open **Devices** and click **Scan**.
4. Select a discovered BLE peripheral. The popover closes on connect.
5. Fields appear automatically as each device sends data; metrics that are not being received stay hidden.

The toolbar holds the keys: **Workout ▾** (a popover with Run / Ride / Mock swim and the JSON plan library, replaced by **Stop ▾** while a workout runs: **Finish workout**, **End plan · Free ride** during a plan, and the plan library to start or switch plans without ending the workout), **Devices**, **ERG Mode**, **Customize**, **Overlay** and **Quit**. The keys have no keyboard shortcuts. Everything about connections lives in the Devices popover — scan, connection status and the device list — so the main window is just the metric canvas.

The toolbar floats over the canvas rather than taking a strip of the window, so panels can go anywhere, including where the keys used to be. Drag it by its **⣿ TRAINPANE** grip (any time, not just while customizing) and **⇅** / **⇄** turns it between a row and a column. Its position is kept as a fraction of the room around it, so one pushed against an edge stays there when the window resizes or keys come and go, and it can't be dragged out of the window. **Reset** puts it back at the top left. Popovers open away from the edge it sits against. Overlay mode hides it, and since the canvas is the whole window in both modes, panels don't move when overlay mode turns on or off.

The sample allows one connected peripheral at a time. Advertisement discovery is restricted to the devices this app targets: it lists only peripherals whose name contains `KICKR RUN`, `KICKR CORE`, `COROS` or `Zwift Ride`, plus any peripheral that advertises the Heart Rate Service or a Zwift controller service, whatever its name.

**Connected devices and disconnecting.** Every scan also asks the system which peripherals it already has a link to (`retrieveConnectedPeripherals`), and those are listed regardless of name, so whatever is holding the trainer is visible even after it stops advertising. Rows in the Devices popover are sorted live-links-first and labelled by ownership:

| Row | Meaning | Click does |
| --- | --- | --- |
| `◆ … [ DISCONNECT ]` (cyan) | this app owns the link | stops ERG, then drops the link |
| `◈ … [ IN USE · CONNECT ]` (amber) | another process on this Mac owns it | opens an independent second link |
| `· … [ CONNECT ]` | advertising, nothing holds it | connects |

**Drops mid-workout.** When a device drops on its own during a workout (not when you
disconnect it), the workout keeps running and the app reconnects to it, waiting up to five
minutes before giving up and treating it as disconnected. Engine time holds while its data
is missing. A trainer that comes back is taken under control again: an ERG plan writes its
current target, manual ERG goes back to the watts it held, and virtual gears resend the
grade. The log has `Reconnecting to …` and `Reconnected … after N s`. The rules (what is
waited for, retries, giving up, when the workout ends, manual ERG coming back) are in the
core, `core/src/links.rs`, with tests; the apps only make the Bluetooth calls.

A link owned by another process cannot be closed from here — only its owner can release it, so `disconnect` ignores those. `CBPeripheral.state` reports only this process's connections, which is why ownership comes from the system query rather than the peripheral. The query needs explicit service UUIDs (there is no wildcard), so coverage is the fitness profiles plus the common generic services; classic Bluetooth accessories such as AirPods are invisible to CoreBluetooth and never appear.

**Crash reports.** If TrainPane crashed last time, it asks on the next launch whether to send macOS's crash report and that session's log to the TrainPane API, with an optional note (`CrashReporter.swift`). Nothing is sent without a yes. Reports are kept for 90 days; `backend/scripts/crash-reports.js` lists and saves them.

**First run.** A setup sheet walks through what TrainPane does, a safety notice that has to be accepted (ERG mode on bike trainers; treadmills are never controlled), Bluetooth and pairing, signing in and connecting Strava, and miles or kilometres (`Onboarding.swift`). **Help → Setup & Safety…** shows it again; raising `Onboarding.version` shows it to everyone on their next launch.

**Staying awake.** While TrainPane is the app in front, or a workout is running, the display and the Mac don't idle to sleep (`KeepAwake` in `App.swift`). Closing the lid or sleeping by hand still works.

**Quitting.** Every quit route — the **Quit** key, **⌘Q**, the app menu, closing the window — goes through `applicationShouldTerminate`. If a workout is still running, or a finished one has not been pushed (not sent to TrainPane when signed in, not sent to the webhook otherwise), it first asks: **Push…** (**Stop & Push…** for a running workout) cancels the quit and opens the **Push ▾** popover, **Quit Without Pushing** discards the workout, **Cancel** stays. It then defers termination (`.terminateLater`) while it cleans up: FTMS Stop so the trainer leaves ERG, then the BLE link and the workout timer. Termination is never delayed when nothing is connected. The saved panel layout is kept — use **Reset** while customizing to go back to defaults.

## Workout panes

Starting a workout from **Workout ▾** creates two panes — three with a plan — that
disappear again when you stop:

- **Engine** — a timer of *working* time. It only advances while telemetry is fresh (a reading within the last 3 s) **and** shows movement: non-zero pace for a run, non-zero power for a ride, a non-zero heart rate for a mock swim. The unit slot reads `LIVE` while it counts and `HOLD` while it is paused, so a stopped treadmill, a coasting descent or a dropped sensor all park the clock instead of inflating it.
- **Elapsed** — wall-clock time since the start, for every workout type (run distance lives in the Distance panel). The line under it adds working time. With a plan loaded, a second, smaller clock beside the elapsed time counts down the current step (`STEP LEFT`, or `STEP · HOLD` while the engine is parked), the line under switches to the plan's step ordinal (`3/8`) and time left in the *whole* plan, and a bar along the bottom edge tracks progress across the entire plan rather than just the current step — the Plan pane covers the current step in detail, this one covers where you are in the session.
- **Plan** — only with a JSON workout loaded. Title is the step and its position (`SS · 3/8`), the readout is the current target (watts, or pace per mile), the line under it counts the step down and names the next target, and a bar along the bottom edge shows how far through the step you are. A **▸ Steps** strip under the pane opens a dropdown of the whole plan — every step with its length and target, repeats expanded, finished steps ticked and the current one lit; a long plan scrolls inside it and keeps the current step in view. See [Structured workouts](#structured-workouts).

All three are ordinary panels: move, scale, minimize and restore them like any other metric.

## Structured workouts

A workout can be written as JSON and loaded from **Workout ▾**. The popover lists every
`*.json` in `~/.config/trainpane/workouts/` and has an **Open…** key for a file
anywhere else. `Run` and `Ride` still start a plan-less workout. Two examples are in
[`examples/workouts/`](examples/workouts) — copy them into the library directory to see
them listed.

**Workout ▾ → Create…** opens the workout creator, a window covering most of the screen
(not a movable panel). Name the plan, pick Bike or Run, and build it from steps and repeat
blocks: each step has a name, a length (`45` minutes, `5:00` or `1:30:00`; a run step's
**TIME / MI** key switches it to miles, such as `1.5` or `0.25`, converting the length at
the step's pace; `to 9 mi` runs until the workout reaches 9 miles), a target in watts or pace per mile, an optional ramp to a second target and, for a ride, ERG on or
off. A profile of the whole plan redraws as you type, and the core validates the plan on
every edit, so the status line shows the same error a broken file would. **Save** (⌘S)
writes `<name>.json` into the library, asking before it replaces a different plan;
**Save & start** also starts the workout; **Open…** loads a plan from anywhere to edit;
**Guide** opens [trainpane.com/workouts](https://trainpane.com/workouts/), the guide to
writing plan files by hand (`web/workouts/`).
The **Library** column down the left lists every saved plan: pick one to edit it, or ✕
(or **Delete** in the header, for the plan open) to move it to the Trash or Recycle Bin
after asking. A deleted plan stays in the editor, unsaved, so it can be saved straight
back. Renaming a plan and saving moves its file rather than leaving a copy under the old
name. In the **Workout ▾** list, ✎ beside a plan opens it in the creator.

```json
{
  "version": 1,
  "name": "Sweet spot 3x12",
  "sport": "bike",
  "steps": [
    { "name": "Warmup", "seconds": 600, "watts": 140, "toWatts": 200 },
    { "repeat": 3, "steps": [
      { "name": "SS", "seconds": 720, "watts": 245 },
      { "name": "Recover", "seconds": 300, "watts": 130, "erg": false }
    ]},
    { "name": "Cooldown", "seconds": 300, "watts": 120 }
  ]
}
```

```json
{
  "version": 1,
  "name": "Progression run",
  "sport": "run",
  "steps": [
    { "name": "Easy", "seconds": 900, "pace": "9:30" },
    { "name": "Build", "seconds": 900, "pace": "9:00", "toPace": "7:45" },
    { "name": "Float", "seconds": 300, "pace": "10:00" }
  ]
}
```

A run step can be measured in miles instead of time, and a plan can mix the two:

```json
{
  "version": 1,
  "name": "Quarter repeats",
  "sport": "run",
  "steps": [
    { "name": "Warmup", "miles": 1, "pace": "10:00" },
    { "repeat": 6, "steps": [
      { "name": "Quarter", "miles": 0.25, "pace": "6:45" },
      { "name": "Jog", "seconds": 90, "pace": "11:00" }
    ]},
    { "name": "Cooldown", "seconds": 600, "pace": "10:30" }
  ]
}
```

| Key | Where | Meaning |
| --- | --- | --- |
| `sport` | plan | `bike` or `run`. Picks the workout mode, so starting a plan starts the workout. |
| `name` | plan, step | Optional. A plan falls back to its filename, a step to `STEP n/m`. |
| `erg` | plan, step | Bike only. Holds ERG by default — the field is optional, only needed to opt out (`"erg": false` at the plan level, or on one step for a free-ride block inside an ERG workout). |
| `seconds` | step | Step length, in **engine seconds** — see below. |
| `miles` | run step | Instead of `seconds`: the step ends once the workout has covered this distance since it began. Decimals allowed (`0.25`). A ramp (`toPace`) changes speed evenly over the distance. |
| `meters` | run step | Like `miles`, in metres, for track reps (`"meters": 400`). The Plan pane shows these steps and their countdown in metres. |
| `untilMiles` | run step | Instead of a length: the step runs until the **workout's** distance reaches this many miles, however far the steps before it got. With timed steps covering 6.4 miles, `"untilMiles": 9` is a 2.6-mile step; already past 9 miles, it is skipped. The steps list shows it as `to 9 mi`. |
| `watts` / `toWatts` | bike step | Target watts. Add `toWatts` for a linear ramp from one to the other; a step without it is steady. A step with `"erg": false` may leave out `watts` to be ridden by feel: the Plan pane shows `FEEL`. |
| `hideClock` | plan | `true` runs the workout without its clock: the Plan pane shows the step (name, target, what's next) but not its time or distance left, and the Elapsed pane leaves out the step countdown and the time left overall. Hold **SHOW** in the Plan pane's title bar to see them while it's held. Everything comes back when the plan is done. The workout creator's **Hide clock** key sets it. |
| `ftpTest` | plan | Bike only. `ramp` or `twentyMinute` marks the plan as an FTP test, which reports an estimate when the workout ends (see below). |
| `pace` / `toPace` | run step | Target pace per mile as `"m:ss"`, with `toPace` for a ramp. Ramps interpolate *speed*, so the belt ramps linearly. |
| `repeat` + `steps` | step | Repeats a block of steps. One level only. |

Loading is all-or-nothing and the error says which step is wrong, so a typo never starts a
half-parsed workout. Rejected: an unknown `sport`, no steps, `seconds` of zero or less,
more than one of `seconds`, `miles`, `meters` and `untilMiles` on one step, a distance of zero or
less (or over 100 miles) or on a bike step,
watts outside 0–2000, a pace outside 3:00–30:00 per mile, bike keys in a run step (or the
reverse), and nested `repeat` blocks. A bad file does not hide the rest of the library: the
popover lists files and validates the one you start.

**Plan time is engine time.** A timed step runs on the Engine pane's clock, not the wall
clock, and a distance step on the workout's distance (the Distance pane's count, from the
treadmill or integrated from its speed), so everything that parks Engine parks the plan at
the same instant and resumes it mid-step: a stopped treadmill, a coasting descent, a
dropped sensor. The Plan pane's `STEP LEFT` clock, beside the target, then reads
`STEP · HOLD` and stops counting. For a distance step it counts down miles (`0.32 mi`).
A distance step's time is estimated from its pace for the plan's profile, the creator's
total (shown with `≈`) and the Elapsed pane's time left overall; an `untilMiles` step's length
is estimated from the steps before it, timed ones at their pace, until it begins.

**Step chime.** The app plays a chime as the plan moves to its next step and when it
finishes (macOS's Glass sound, Windows' Asterisk). **SOUND** in the Plan pane's title bar
turns it off and on; the choice is remembered.

**ERG following.** A bike plan holds ERG by default on a compatible trainer — no `"erg"`
key needed. Control is requested once when the plan starts; if the trainer refuses it —
Zwift already holds it, say — the plan still runs as a target display. Targets are
quantized to 5 W and written at most once every 5 s, with a step boundary always written
immediately, so a ten-minute ramp is a few dozen writes rather than a few thousand. A step
with `"erg": false`, and the end of the plan, each send one FTMS Stop so the trainer is
released; the workout itself keeps running and recording, so a cool-down after the last
step still counts.

The ERG panel always shows an ◉ ON / ○ OFF toggle, plan or no plan. Tapping it during a
plan pauses the hold (even mid-step) or forces it on (even through a free-ride step)
without the plan fighting back on the next tick; the override sticks until you tap again
or the workout stops.

**Changing course mid-workout.** **Stop ▾** opens a popover rather than ending the
workout outright. **Finish workout** ends it and offers the push, as before. During a plan,
**End plan · Free ride** (**Free run** on a run) drops the plan and releases ERG while the
workout keeps recording. The plan library below it starts a plan from where you are, in a
free ride or in place of the plan running: its first step begins now, and an `untilMiles`
mark still counts the workout's distance. Only plans for the workout's sport are offered.
To ride free for the whole workout, start it with **Ride** (or **Run**) instead of a plan.

**FTP tests.** Two plans are built in, so they are listed under **Plans** with no files
(`core/plans/`):

- **FTP ramp test**: a 5-minute warmup, then one-minute ERG steps from 120 W, 20 W higher
  each minute (up to 600 W). Ride until you can't hold the target, then press **Stop**.
  FTP is 75% of your best 1-minute power.
- **FTP 20-minute test**: a warmup with three fast spins, a hard 5-minute blow-out, 10
  minutes easy, then 20 minutes all out ridden by feel (ERG off; shift with the gears),
  and a cooldown. FTP is 95% of your best 20-minute power.

The best power is taken over the whole recording, by its own clock, paused seconds
included. When the workout ends the **Push ▾** popover shows the result on an **FTP** row
(for example `233 W · 75% of best 1-min power, 310 W`) and the session log records it.
Signed in to TrainPane, the result is also saved to
the account (`PUT /api/me/ftp`) as soon as the workout ends, whether it is then pushed or
trashed, and the Account popover shows it. There is no estimate if the rider never held power for
the whole window: a ramp stopped in its first minute, or a 20-minute effort cut short.

**Runs are display only.** The Plan pane tells you the pace to hold; the app never writes
a target speed to the treadmill. FTMS has an opcode for it, but this app neither
implements nor tests it, and a belt is not something to drive on an untested path.

## TrainPane account

The **Account** key signs in to TrainPane with email and password or Google, on
Authgear's hosted page in a browser sheet. Signed in, it shows:

- **Connect with Strava** (Strava's own button) / **Disconnect Strava**: Strava's consent page opens in the same kind
  of sheet and comes back to the app when done. The TrainPane API holds the Strava tokens;
  the app never sees them.
- **Login settings** (Authgear's page: password, linked Google login, deleting the login)
  and **Sign out**.
- **Delete account**, after a confirmation: the API disconnects Strava and deletes every
  workout it holds, and the app signs out. Activities already on Strava stay there, and the
  Authgear login stays until it's deleted from Login settings.

The app keeps the Authgear refresh token in the Keychain, read once per launch and held in
memory after that. macOS asks before an app reads an item that a differently signed build
wrote (ad hoc dev builds get a new signature on every build, and 0.4.21 was the first
Developer ID release), once per read until **Always Allow**; reading once per launch keeps
that to one prompt.

### Pointing the app at a server

The production Authgear project (`https://trainpane.authgear.cloud`, client ID
`8aeae66fb1d40eb3`) and API (`https://api.trainpane.com`) are built in. To point a dev
build elsewhere, write any subset of `~/.config/trainpane/account.json`:

```json
{
  "apiUrl": "http://localhost:4000"
}
```

(`authgearEndpoint` and `clientId` work the same way.) `TRAINPANE_AUTHGEAR_ENDPOINT`,
`TRAINPANE_AUTHGEAR_CLIENT_ID` and `TRAINPANE_API_URL` override the file, one value at a
time. Server setup: [backend/README.md](backend/README.md).

## Pushing a workout to Strava

Stop a workout and the **Push ▾** popover opens by itself, showing exactly what would be
sent, with **Push to Strava** or **Trash**. Close it without choosing and the **Push ▾** key
stays on the toolbar until you do.

**Signed in to TrainPane:** **Push to Strava** posts the workout to the API, which uploads
it straight away: pushing is the confirmation. The popover follows the upload until Strava
names the activity and offers **View on Strava**. Pushing again is harmless: the API
answers a repeated `workout_id` with the job it already has. Without Strava connected,
the popover offers **Connect with Strava** first.

**Not signed in (webhook):** the app posts the
workout to whatever endpoint `push.json` names. Legacy setup: it is queued on
[peter-lee-gifford.com](https://peter-lee-gifford.com), which owns the Strava OAuth token,
and is pushed only when you approve it there.

1. Run a workout. Every second of it is recorded — speed, power, heart rate, cadence,
   incline and the engine flag.
2. Stop the workout. A **Push ▾** key appears on the toolbar.
3. Open it to see exactly what would be sent: activity name and type, start time,
   elapsed and working time, distance, the averages and maxima, and the sample count.
4. **Push to webhook** posts it to `POST /workout-push/ingest` on the site. That endpoint
   only stores the workout as `pending_approval` — it never contacts Strava.
5. Approve it on the site's **Workout Queue** page (`/workout-push`), which lists every
   queued workout with its telemetry and is the only thing that writes to Strava. The
   approve handler refuses anything that is not `pending_approval`, so a workout cannot
   be pushed twice or after being rejected.

Configure the endpoint and device token in `~/.config/trainpane/push.json`:

```json
{
  "endpoint": "https://hooks-28xd.onrender.com/workout-push/ingest",
  "token": "<the backend's MCP_API_KEY>"
}
```

`TRAINPANE_PUSH_ENDPOINT` and `TRAINPANE_PUSH_TOKEN` override the file, which is how the
integration test points at a local backend. The token is optional; when set it goes out
as `Authorization: Bearer …` and is checked by the site's existing auth middleware.

The app was called KICKR Telemetry, then Wattpane, before it was renamed to TrainPane. On first launch, TrainPane moves an existing `~/.config/wattpane` (or, failing that, `~/.config/kickr-telemetry`) with its plans and `push.json` to `~/.config/trainpane`, unless that directory already exists. Session logs from before the rename stay in `~/Library/Logs/Wattpane`.

Treadmill runs are sent as `Run`, trainer rides as `VirtualRide` and mock swims as
`Workout`, all flagged `trainer: true`. The site turns the sample series into a TCX file and pushes it through
Strava's file-upload endpoint, so heart rate, power, and cadence reach Strava as real
streams rather than only the averages in the description — this is also why third-party
tools that read Strava (e.g. intervals.icu's Training Load) have data to work with.
Samples are decimated to 1200 before sending — a three-hour workout still encodes to
about 126 kb, inside the site's 500 kb request limit — and the backend caps what it
stores/converts to TCX at 5000, so more resolution can flow through without a code
change on either side.

Each workout gets a UUID when it starts (`workout_id` in the payload, also in the session
log). The backend can use it to drop a retried push and as Strava's `external_id`; the
current site ignores it.

## Saving a workout as TCX

**Save TCX…** in the **Push ▾** popover writes the finished workout to a Garmin TCX file,
for uploading by hand to Strava, Garmin Connect or intervals.icu. It needs no push config
or backend. The file has the same streams the site sends Strava (heart rate, power as
TPX `Watts`, crank or running cadence, distance from speed), built by the Rust port of the
site's encoder in `core/src/tcx.rs`, but keeps every sample rather than the 1200 the push
is decimated to.

## Landscape

**Extras → Landscape** opens a panel of endless ink-wash hills that scroll by distance
travelled, with an ink runner or rider standing in front of them and a post at every whole
mile or kilometre (the same MI/KM choice as the Distance panel). The scenery is
[shan-shui-inf](https://github.com/LingDong-/shan-shui-inf) by Lingdong Huang (MIT),
vendored unmodified in `vendor/shan-shui-inf` and loaded from the app bundle — nothing is
fetched from the network. `apps/macos/Pro/landscape-bridge.js` is injected into that page to hide its
own controls, lay the scenery out in depth, scroll it, and draw the figure; the app calls
it twice a second.

- **Runs** move the scene by the treadmill's speed, integrated over time like a ride's, so
  it glides rather than stepping with the treadmill's whole-metre distance readout.
- **Rides** have no distance of their own (a trainer reports power, not speed), so the
  core's `landscape` module estimates the speed that power would hold on a flat road
  (85 kg rider and bike, CdA 0.32 m², Crr 0.005 — 200 W is about 34 km/h) and integrates
  it. This distance is display only: it is not recorded, pushed, or shown in the Distance
  panel.
- **During a workout** the scene follows the workout itself, not the panel: the workout
  counts its landscape distance from its start whether or not the panel is open (a ride
  only while the engine runs), and its start time seeds the hills. Opening the panel
  mid-workout shows the same scene at the workout's distance.
- **A new workout** starts a new scene from zero, with new hills. When a workout ends, the
  scene carries on from where it finished.
- **Outside a workout** the panel works out what to show from the connected sensors: a
  treadmill reporting distance moves a runner, a trainer reporting power moves a rider,
  and with neither the scene holds with no figure.

**Depth and speed.** The bridge splits the generator's scenery into three depth layers
by how near each piece sits: far hills move at a quarter of the ground's speed and fade
into the paper, middle ones at about half, near ones with the ground, and a band of grass
and stones in front moves faster still. A run's camera sits closer than a ride's (14
scenery units per metre against 11), so a 3 m/s run still visibly moves and a ride
still feels quick. Updates arrive
twice a second; between them the scene carries on at the speed they showed, so it moves
steadily instead of lurching toward each one.

**Drawn off the page's thread.** Each layer is a strip of tiles, one per 512-unit chunk,
slid with a CSS transform. A Web Worker runs the page's own generator scripts, plans and
draws each tile two chunks ahead of the view, and hands the page a finished bitmap
(OffscreenCanvas; before macOS 13.3, the SVG instead), so a mountain being generated never
holds up a frame and the page holds a few dozen elements rather than tens of thousands of
SVG paths. Tiles behind the figure are dropped. On opening, the view fills in over a
moment as the first tiles arrive.

**Time of day.** The paper follows the computer's clock: a wash multiplied over the scene
turns warm at dawn and dusk and blue at night, a red ink sun crosses the sky by day behind
the hills, and a pale moon shows at night. It updates once a minute. `?hour=21` on the
page pins the hour, for previewing.

## Equipment reports

When a workout ends and you're signed in, the push popover lists each device the workout
used (by name, with what it was used for: power, ERG, heart rate…) and a ✓ / ✕ for whether
it worked, with a note under a ✕. **Share equipment reports with TrainPane** (off until
ticked once, then remembered) sends a report when you push or trash the workout:
- for each device, its name without the serial-like ending, its maker, model and firmware
  (read from the Device Information service on connect), the services it offers and what
  the workout used it for;
- how long it was connected, its drops, its longest gap in data, its connect time and
  failures, and how many control-point writes the trainer accepted or refused;
- your marks;
- the app version, the OS and, on Windows, the Bluetooth adapter.

It carries no samples, power, heart-rate or location. The core builds the report
(`core/src/equipment.rs`) and the API keeps one per workout (`POST /api/device-reports`).
They are deleted with the account. **Help → Equipment Reports…** shows what was sent and
the same setting. Connected devices in **Devices** show their maker and firmware once read.
The server totals the reports every week by model, firmware and role (`src/hardware.js`);
`backend/scripts/hardware.js` prints the totals. They will feed the user-confirmed part of
[trainpane.com/hardware](https://trainpane.com/hardware/) once the threshold is decided. The
design is in [`docs/hardware-and-usage-data.md`](docs/hardware-and-usage-data.md).

## Usage data

Off unless the athlete ticks **Share usage data**, on the last step of the first-run setup
or under **Help** (macOS: a checkmark item; Windows: the Help popover). When it's on, the
app counts these and sends them about once an hour to `POST /api/usage`, under a random
install ID that isn't the account's:
- launches and updates;
- minutes each extra panel is open;
- for each workout, its kind and length, whether it followed a plan or used ERG, gears,
  overlay mode or the step chime, and whether it was pushed, trashed or left;
- whether pushes reached Strava and how long they took;
- warnings and errors per log target (never the message);
- Landscape frame times;
- the furthest first-run step.

The list is fixed in the core (`core/src/usage.rs`), and the API keeps only those fields
(`src/routes/usage.js`). Unsent counts wait in `usage-pending.json` in the config folder.
Turning it off deletes them. Batches expire after 90 days. `backend/scripts/usage.js [days]`
sums them.

## Territory

**Held back:** Extras doesn't list Territory for now (`ExtraPanelID.offered`, `ExtraPanels.Offered` on Windows), and a Territory panel left open by an older build is closed at launch. The code below stays, and adding it back to those lists brings it back.

**Extras → Territory** opens a top-down capture game. You are the arrow in the middle of the
panel; you start on a small square of home ground (cyan). Ride out of it and you leave a
trail (magenta); close the trail, either by riding back into your ground or by crossing
the trail itself in a full circle, and the trail plus everything it encloses becomes yours,
flashing green for a moment, even ground a bot held. The board is 2000 × 2000 cells
(4 km square). A leaderboard in the corner lists everyone, you and the bots by name, with
the cells of ground each holds, most first.

- **Forward speed is bike power**, converted to flat-road speed exactly as the Landscape
  panel does (200 W is about 34 km/h); one cell is 2 m. No power, no movement. Under
  your arrow are your cells of ground, the speed, the watts behind it and a bar to 60 km/h,
  with **+N CAPTURED** and **TRAIL CUT** flashing above it; each bot's arrow carries its
  name and cells. Speed lines trail every rider, and a 16 m grid slides past underneath.
- **Steer** with **A / D** (or **← / →**) or a paired [Zwift Ride](#zwift-ride-controls).
  Holding a direction turns at 120°/s.
- **Autopilot**: **AUTO** in the title bar, or **Y** on a Zwift Ride, sets the rider
  steering itself in loose loops out of your ground and back, a different one each time,
  as the bots do. Power still sets the speed, and steering by hand takes over while held;
  let go and autopilot heads home from wherever you are. The setting is remembered.
- **W** (or **↑**) pedals at a stand-in 200 W, for playing without a trainer; **S** (or
  **↓**) coasts. The keys are only taken while the panel is open and nothing that types
  (the whiteboard, a web page, the workout creator) has focus.
- **Bots**: five bots (amber, violet, orange, red, mint) ride at 150–240 W, each looping
  out of its ground and back to capture more. Riding over any trail cuts it: the trail
  vanishes, so a bot can cut yours (**TRAIL CUT**) and you can cut theirs. A bot left more
  than 600 m behind starts again near you.
- The board edge is a wall the rider bounces off. There's no reset: the board is meant to
  become shared when the game goes multiplayer, so ground is only ever won and lost by
  riding. A rider left with no ground gets a new start square where they are.

The game is single player: the board is yours alone, and the bots exist only while you
play. **Progress is kept on the TrainPane server** when you're signed in: the panel loads
your board when it opens, saves it at most every 20 s while ground is changing hands, and
again when it closes. The saved board is the ground (yours and the bots') and where
everyone was; trails aren't kept. Signed out, you play a fresh board that isn't kept. If
the board can't be loaded, the panel says **OFFLINE · NOT SAVING** and won't save over
it. The rules live in the core (`core/src/territory.rs`), which also turns the board into
the bytes the server keeps.

## Customizing the panel layout

Each metric (Pace, Distance, Incline, Power, Cadence, Heart rate, plus the Engine, Elapsed and Plan panes above) is shown as its own panel on a free-form canvas. Click **Customize** on the toolbar to rearrange them:

- **Move:** drag a panel anywhere on the canvas.
- **Scale:** drag any edge or corner of a panel, or one of the four white squares near its corners, or pinch on a trackpad. Scale is clamped between 0.5× and 3×.
- **Minimize:** click the **▁** box in a panel's title strip. The panel shrinks to a chip in the same spot on the canvas.
- **Restore:** click a chip while **Customize** is on. The panel grows back where the chip sits, at the scale it had (from the bar, at its old position).
- **Move a chip:** drag a chip while **Customize** is on to put it anywhere on the canvas; it stays there, overlay mode included. Drop it back on the bottom strip to return it to the bar. A click without dragging still restores the panel (on Windows, on release).
- **Remove:** click the **✕** box next to **▁** (or the **✕** on a chip in the minimized bar) while **Customize** is on. The panel leaves the canvas and the minimized bar altogether.
- **Bring back:** while any panel is removed, a **Removed ▾** key sits in the toolbar. It lists every removed panel, connected sensor or not; click one to return it to the place, size and minimized state it had, or **Bring all back**.
- **Reset:** the **Reset** button restores the default arrangement (un-minimizing, bringing back everything, returning moved chips to the bar, and the toolbar to the top left).

Any panel can also carry dropdown sections (`PanelContent.sections`): each is a ▸/▾ strip hung below the tile that opens a list of rows without moving or resizing the tile itself. The Plan pane's step list is the first; another panel gets one by returning sections from `panelContent`.

A minimized field is still live: the chip shows its current value, so the bar works as a compact readout row rather than a parking lot. Chips stay visible with **Customize** off, but only respond to clicks while customizing, which keeps the layout locked during a workout. Minimized panels claim no click region in overlay mode.

Turn **Customize** off to lock the layout during a workout. Positions, sizes, minimized state and the removed list are saved to `UserDefaults` (on Windows, the settings file, under the same keys) and restored on the next launch; layouts written by older builds decode with nothing minimized. Panels only appear once their metric is being received, but their saved position and size are kept for when the data returns. The window is resizable; panel positions are stored as fractions of the canvas so they track window resizing.

In overlay mode, clicks on the visible metric panels and the **Exit overlay** button remain in the app. Clicks outside those regions pass through to the windows behind it. Panels do not move when you switch: the canvas is the whole window in both modes, with the toolbar hidden over it, and the title bar style is not changed, so the canvas rect is identical in both modes. Since positions are fractions of that rect, any change to it would shift every panel.

The **Overlay** key switches to the transparent overlay and the **Exit overlay** key, top right, switches back. On the Mac the panels float in their own panel while the overlay is on, so the app's window is hidden; brought back (from the Dock, say), it shows a large **Exit overlay** button instead of an empty frame. **Escape** also leaves the overlay, the one keyboard shortcut kept for it, as a way out when the pointer is passing through; it acts on the focused window, so click the overlay (or the app icon) first if another app has taken focus.

## ERG mode

ERG mode drives a compatible FTMS trainer such as the KICKR CORE to hold a target power. Open the **ERG Mode** page from the main window, then:

1. Connect the trainer so the app discovers the FTMS Fitness Machine Control Point (`0x2AD9`). The page enables once control is available.
2. Click **Request control** to take control of the trainer.
3. Set the target watts by dragging the segment bar or with the **-25 / -5 / +5 / +25** keys, then click **Set target**.
4. Click **Stop** to release the target.

The trainer's control-point responses (accepted, not supported, invalid parameter, operation failed, or control not permitted) are written to the session log, not shown in the panel. If another app such as Zwift already controls the trainer, control is refused.

## Virtual gearing

As soon as a controllable trainer connects, and on a ride whenever ERG is off (no plan, a
free-ride step, or ERG switched off), the trainer rides like a road and you shift through
24 virtual gears — no workout needs to be running. The ERG panel shows **ERG OFF · GEAR**
with the gear and −/+ buttons; **−** and **=** on the keyboard and the Zwift Ride's
shifters shift too. The app starts in gear 12, close to riding the trainer with no
gearing, and the gear you're in carries into the next ride.

Gear 1 turns the virtual wheel at half the trainer's speed and gear 24 at double, evenly
spaced in proportion. The app puts the trainer in FTMS simulation mode (Set Indoor Bike
Simulation Parameters, `0x11`) and sends the grade that makes riding at the trainer's
speed cost what the geared speed would on a flat road (`core/src/gearing.rs`), updated
as the speed changes (at most once a second) and at once on a shift. When ERG comes back
on, it takes over; when a run starts, the trainer is left on a flat 0 %. Speed shown
elsewhere still comes from power, so gearing changes how hard a cadence feels, not how
fast you go.

## Zwift connection considerations

BLE peripherals may limit the number of simultaneous central connections. If Zwift already owns the KICKR RUN connection, this sample may be unable to connect to it. This app does not bypass that limitation.

Possible remedies include:

- Close Zwift while testing.
- Use a sensor that supports multiple BLE connections.
- Use a separate broadcast-capable sensor or bridge.

## Editions

The full source, `Pro/` included, is public as a one-commit snapshot at
<https://github.com/pgiffy/trainpane-public>; this repo, with its history, is where work and
releases happen. The code is still split in two, left from an earlier plan to open-source
only a free edition: the free
edition is this repo minus every `Pro/` folder (live panels, devices, Run/Ride/Mock swim
workouts with ERG and gearing, structured workout plans and the workout creator, overlay
mode, push to a webhook (`push.json`) and Save TCX), and the released app adds the
TrainPane account and Strava, the extra panels (Landscape, Territory, Whiteboard, Race Day,
Web Page, Stopwatch), equipment reports, usage data, feedback, crash reports and, on
Windows, auto-updates.

- Code in `apps/macos/Pro/` or `apps/windows/Pro/` is reached from shared files only inside
  `#if PRO` blocks.
- The build compiles `Pro/` whenever the folder exists. `make build EDITION=free` and
  `dotnet build apps/windows -p:Edition=Free` still build without it, but no CI checks that
  build any more, so it may break.

## Project layout

```text
.
├── apps/
│   └── macos/                 # SwiftUI app
│       ├── App.swift          # @main entry, AppDelegate teardown, AppPaths
│       ├── SensorStore.swift  # BLE central/peripheral, telemetry, ERG, workout tick
│       ├── Stores.swift       # panel identity + persisted layout
│       ├── Theme.swift        # design system: palette, CRT chrome, helpers
│       ├── PanelContent.swift # snapshot → panel readout mapping
│       ├── MovablePanel.swift # the unified movable-box container
│       ├── Chrome.swift       # reusable buttons, device rows, minimized chips
│       ├── ContentView.swift  # root view, canvas, popovers, window/overlay plumbing
│       ├── Onboarding.swift   # first-run setup and the safety notice
│       ├── SessionLog.swift   # per-launch log file, core log sink, export
│       ├── WorkoutPush.swift  # webhook push config (push.json) and HTTP client
│       ├── PlanLibrary.swift  # where plan files live; parsing is in the core
│       ├── WorkoutCreator.swift # the workout creator window
│       ├── Info.plist
│       ├── Assets/
│       └── Pro/               # paid edition only (see "Editions")
│           ├── ExtraStores.swift  # extras/race/web/landscape/territory stores
│           ├── ExtraPanels.swift  # Whiteboard, Race Day, Web Page panels
│           ├── LandscapePanel.swift # Landscape panel: drives the vendored scenery page
│           ├── landscape-bridge.js  # injected into that page: scrolling, figure, markers
│           ├── TerritoryPanel.swift # Territory panel: keyboard/Zwift Ride input, board drawing
│           ├── Account.swift      # TrainPane sign-in, Keychain, Strava connect, push to the API
│           └── …                  # equipment reports, usage data, feedback, crash reports
│   └── windows/               # C# WPF app over the same core; mirrors apps/macos file by file, Pro/ included (see its README)
├── core/
│   ├── src/                   # Rust core: decode, plan, distance, landscape, gearing, territory, zwift, recording, tcx, device, logging
│   └── uniffi-bindgen/        # generates the Swift bindings (`make bindings`)
├── backend/                   # TrainPane API: accounts, Strava connections, ingest, upload worker
├── docs/
├── examples/
│   └── workouts/
├── vendor/
│   └── shan-shui-inf/         # scenery generator for the Landscape panel (MIT, unmodified)
├── Cargo.toml
└── Makefile
```

## Current limitations

- ERG control is minimal: Request Control, Set Target Power, and Stop only. No feature gating (`0x2ACC`), spin-down, or other control-point procedures.
- A run plan is a target display; the app never writes a treadmill target speed.
- Plan steps are time-based. No distance-based steps, FTP percentages, cadence or heart-rate targets, and no `.zwo` import.
- No persistent workout recording.
- The FTMS decoder covers the fields currently displayed, not every optional FTMS field.
- Live hardware validation depends on having a KICKR RUN or compatible BLE device available.

## Clean build

```sh
make clean
```

## License

MIT; see [LICENSE](LICENSE). `vendor/shan-shui-inf/` keeps its own MIT license.
