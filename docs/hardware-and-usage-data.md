# Hardware reports and usage data

Part 1 is the hardware confirmation asked for on 2026-10-17. Part 2 is other data worth
collecting. Part 3 covers what the privacy policy and the Strava rules need before any of
it ships. Decisions were made on 2026-10-17 (see the end).

**Status (2026-10-17):**
- Part 1 is built, including the weekly totals (`backend/src/hardware.js`,
  `scripts/hardware.js`) and the site page (`web/hardware/`), which lists "Tested by us"
  for now. The threshold for listing user-confirmed devices is 2 riders (below).
- Part 2 is built: rows 1–8 and 10, opt-in, own API, 90 days (`core/src/usage.rs`,
  `backend/src/routes/usage.js`, `scripts/usage.js`).

## 1. Hardware reports

### The gap

The supported hardware list can only come from real tests, and only three devices are on
hand: KICKR RUN (treadmill), KICKR CORE (trainer, ERG) and a COROS heart-rate band. All
other devices have to be confirmed by users.

### What the athlete sees

When a workout ends, the push popover gets a short **Equipment** section, one line per
device used in the workout:

```
EQUIPMENT                      WORKED?
KICKR CORE 1A2B   power · ERG   [✓] [✕]
HRM-Pro 1234      heart rate    [✓] [✕]
                  ☐ Share equipment reports with TrainPane
```

- ✓ or ✕ is optional, and leaving both blank is fine. ✕ opens a one-line note ("ERG
  lagged", "dropped twice").
- The share box is off until the athlete turns it on once, then it stays on. Off means
  nothing about the devices is sent.
- Reports go out with **Push** and with **Trash**: a workout someone won't keep still says
  whether the hardware worked. Not signed in means nothing is sent.
- Help → **Equipment reports…** lists what was sent and turns sharing off.

### What a report holds

Per device, for one workout:

| Field | Example | Source |
|---|---|---|
| Advertised name, serial-like suffix removed | `KICKR CORE` | The advertisement; `1A2B` dropped, since it can identify a unit |
| Manufacturer, model, firmware, hardware revision | `Wahoo Fitness`, `KICKR CORE`, `4.2.1`, `5` | The Device Information service (`0x180A`). **New:** the app doesn't read it yet |
| Services seen | FTMS, Cycling Power, Heart Rate, RSC, Zwift Ride | Discovery |
| What it was used for | power, cadence, ERG, simulation/gearing, speed, incline, distance, heart rate, footpod, controls | The app's own routing |
| Connection drops, and seconds connected | `2`, `3540` | New counters |
| Control results | ERG requests accepted/refused, first-target latency in ms | FTMS control point responses |
| Data gaps | longest gap without data in seconds | New |
| The athlete's verdict | ✓ / ✕ / none, plus the note | The popover |

With the report: app version, OS and version (`macOS 15.3`, `Windows 11 23H2`), the
Bluetooth adapter on Windows (the Windows stack differs by adapter), workout kind
(run/ride/swim), and workout length. It carries no workout data such as samples,
location, heart-rate values or power numbers. The workout ID links the report to its
workout only on our side.

### Server

- A new `DeviceReport` collection: `userId`, `workoutId`, the fields above, and
  `createdAt`. It is kept apart from `WorkoutJob` so a report outlives the workout's
  upload job.
- New routes:
  - `POST /api/device-reports`, idempotent on `workoutId`.
  - `GET /api/device-reports`, which lists the athlete's own reports.
- Deleting the account deletes the athlete's reports.
- A weekly aggregate (model × firmware × role → reports, ✓ share, drops per hour) feeds
  the public **Supported hardware** page:
  - **Tested by us:** KICKR RUN, KICKR CORE, COROS HR.
  - **Confirmed by users:** ✓ reports from at least 2 different athletes, with no open ✕
    pattern (decided 2026-11-12; was 3).
  - **Reported problems.**

  The page shows counts, never who.

### Build order

1. Read the Device Information service on connect, then log it and show it in Devices.
   This is useful even if nothing is ever sent.
2. Add per-device counters in the core (drops, gaps, control results). The rules live in
   Rust, so Mac and Windows agree.
3. Add the popover section and the share setting on both apps.
4. Add the backend model, routes, deletion and tests.
5. Add the aggregate and the site page.
6. Update the privacy policy (part 3), before step 3 ships.

## 2. Other data worth collecting

Rows 1–8 and 10 are kept, row 9 is folded into part 1 (connect time and connect failures
are in each report), and the rest are cut. All of it would be under one **Share usage data**
setting, separate from equipment reports. Equipment reports get their own setting because
they come with the athlete's verdict.

| # | Data | Why it helps | Sensitivity | Recommendation |
|---|---|---|---|---|
| 1 | App version, OS, CPU (Apple silicon/Intel/x64), launch count per day | Know what to support; when to drop old macOS | Low | **Yes**, opt-out |
| 2 | Update outcomes: from version → to version, success/failure | Velopack and future Sparkle failures are otherwise invisible | Low | **Yes** |
| 3 | Panels used (Landscape, Territory, Web page, whiteboard) and minutes open | Where to spend effort | Low | **Yes** |
| 4 | Features used per workout: plan or free, ERG, virtual gearing, overlay mode, step chime | Same | Low | **Yes** |
| 5 | Workout funnel: started → ended → pushed / trashed / left unpushed | Spots a push flow that loses workouts | Low | **Yes** |
| 6 | Push and upload outcomes: duration to Strava, failure reason codes | The server has most of this already; tie it to app version | Low | **Yes**, mostly server-side |
| 7 | Errors and warnings from the session log, as codes plus counts (no free text) | Find bugs before a crash report | Low if codes only | **Yes**, codes only |
| 8 | Landscape frame times (frames over 20/33 ms per minute) | Check the stutter fix on real Windows/Mac hardware | Low | **Yes**, for a few releases |
| 9 | Bluetooth connect time and failures by device role | Same goal as part 1, without a workout | Low | **Fold into part 1** |
| 10 | Onboarding: steps finished, where people stop | Fix the first run | Low | **Yes** |
| 11 | Workout creator: plans made, steps per plan, sport | Is the creator used, and what to add (distance steps, FTP %) | Low | **Cut** |
| 12 | Territory: sessions, cells won, autopilot share | Whether the game is worth more work | Low | **Cut** |
| 13 | Settings chosen: units, distance goal, overlay shortcut | Defaults | Low | **Cut** |
| 14 | Coarse region (country from the request IP, IP not stored) | Opt-in/out rules per region; launch planning | Medium | **Cut** |
| 15 | Workout metrics (power, heart rate, pace) beyond what's pushed | Not needed for any decision | High (health data) | **No** |
| 16 | Anything read from Strava | Forbidden for analytics by the Strava agreement (§5.3) | — | **Never** |
| 17 | Free text, file names, plan names, web page URLs | Can hold personal details | Medium–high | **No** |

### How it would be sent

Events batch on disk and go up at most once an hour, signed in or not, with a random
install ID that is not the account ID. The event list is fixed in the core, so neither
app can send anything outside it. It goes to our own API (a `UsageEvent` collection kept
90 days), not a third-party analytics service: we already run the server, it keeps the
policy simple, and it needs no new processor.

## 3. Before anything ships

- **Privacy policy:** it says "no analytics, advertising or tracking code". It needs:
  - a section for equipment reports and one for usage data: what each holds, why,
    retention (reports while the account exists; usage events 90 days) and how to turn
    each off;
  - a change to the summary callout.

  Then update the site's privacy page and any app text that quotes it.
- **Consent:**
  - Equipment reports are opt-in (the share box).
  - Usage data is opt-in everywhere: a question on the first-run sheet, defaulting to off.
- **Strava:** nothing in either stream comes from Strava, so §5.3 isn't touched; keep it
  that way.
- **Deletion:** account deletion removes reports. Usage events aren't tied to the account,
  so they expire on their own.
- **Children:** the 16+ rule already covers this; no change.

## Decisions (2026-10-17)

1. Equipment reports go out with the push: when the athlete pushes, and also when they
   trash the workout.
2. The supported-hardware threshold is 2 riders' ✓ reports (decided 2026-11-12).
3. Usage data is opt-in everywhere.
4. Rows 1–8 and 10 are kept, row 9 is folded into part 1, and rows 11–17 are cut.
5. Usage events go to our own API for now.
