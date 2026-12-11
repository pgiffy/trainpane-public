using System;
using System.Globalization;
using System.Linq;
using System.Windows.Media;
using uniffi.trainpane;

namespace Trainpane;

/// <summary>A small labelled clock beside a panel's headline value.</summary>
sealed record PanelClock(string Label, string Value);

/// <summary>Inline on/off control in a panel's title bar.</summary>
sealed record PanelToggle(bool IsOn, Action Action);

/// <summary>Inline −/+ pair in a panel's title bar.</summary>
sealed record PanelNudge(Action Decrement, Action Increment);

/// <summary>Inline segmented control in a panel's title bar; the selected label is lit.</summary>
sealed record PanelSegments(string[] Labels, int Selected, Action<int> Select);

/// <summary>For a plan with hideClock: whether the athlete is holding the Plan pane's SHOW key, which brings its time and distance left back for as long as it is held.</summary>
sealed record ClockPeek(bool Held, Action<bool> Hold);

enum SectionRowState { Plain, Done, Current }

sealed record PanelSectionRow(int Id, string Label, string Value, SectionRowState State = SectionRowState.Plain);

/// <summary>A collapsible list hung below a panel, for detail the fixed-size tile has no room for.</summary>
sealed record PanelSection(string Id, string Title, string Summary, PanelSectionRow[] Rows);

sealed record PanelContent(string Title, string Value)
{
    public string Unit { get; init; } = "";
    /// <summary>Optional second line under the value.</summary>
    public string Detail { get; init; } = "";
    /// <summary>Optional 0…1 progress bar along the bottom edge.</summary>
    public double? Progress { get; init; }
    public PanelClock? Clock { get; init; }
    public PanelToggle? Toggle { get; init; }
    public PanelNudge? Nudge { get; init; }
    public PanelSegments? Segments { get; init; }
    /// <summary>Optional press-and-hold key in the title bar (the Plan pane's SHOW).</summary>
    public ClockPeek? Peek { get; init; }
    public PanelSection[] Sections { get; init; } = Array.Empty<PanelSection>();
}

/// <summary>ERG panel state, from the control-point fields outside the snapshot.</summary>
/// <summary>ERG panel state; Gear is the virtual gear when ERG is off and the gears drive the trainer instead.</summary>
/// <summary>Offset: with a plan, the rider's −/+ on its targets, in watts.</summary>
sealed record ErgReadout(bool Available, bool Engaged, int TargetWatts, bool Manual, int Offset, Action OnToggle, Action<int> OnAdjust, int? Gear, Action<int> OnShift);

/// <summary>Distance unit preference, switched from the distance panel's title bar.</summary>
sealed record DistanceUnits(bool Km, Action<bool> SetKm);
/// <summary>The plan pane's step-change chime, switched from its title bar.</summary>
sealed record StepSound(bool On, Action Toggle);
/// <summary>The START/PAUSE key for a workout with no movement sensor, which runs on the athlete's word instead of on pace, power or heart rate.</summary>
sealed record ManualClock(Action Toggle);

static class PanelContents
{
    public static Color Tint(this PanelId id) => id switch
    {
        PanelId.Pace => Theme.Cyan,
        PanelId.Mileage => Theme.Violet,
        PanelId.Incline => Theme.Amber,
        PanelId.Power => Theme.Hex(0xFF9B2E),
        PanelId.Cadence => Theme.Magenta,
        PanelId.HeartRate => Theme.Red,
        PanelId.Workout => Theme.Lime,
        PanelId.Engine => Theme.Hex(0x2FE0C8),
        PanelId.Plan => Theme.Amber,
        PanelId.Ftp => Theme.Lime,
        _ => Theme.Hex(0x5C6BFF),
    };

    /// <summary>The panel's name when it has no live content to title it, as in the Removed list.</summary>
    public static string Name(this PanelId id) => id switch
    {
        PanelId.Pace => "Pace",
        PanelId.Mileage => "Distance",
        PanelId.Incline => "Incline",
        PanelId.Power => "Power",
        PanelId.Cadence => "Cadence",
        PanelId.HeartRate => "Heart rate",
        PanelId.Workout => "Elapsed",
        PanelId.Engine => "Engine",
        PanelId.Plan => "Plan",
        PanelId.Erg => "Erg",
        _ => "FTP",
    };

    /// <summary>Block glyphs instead of icons: vector icons read too modern next to bitmap type.</summary>
    public static string Glyph(this PanelId id) => id switch
    {
        PanelId.Pace => "»",
        PanelId.Mileage => "▤",
        PanelId.Incline => "◤",
        PanelId.Power => "≡",
        PanelId.Cadence => "◍",
        PanelId.HeartRate => "♥",
        PanelId.Workout => "★",
        PanelId.Engine => "◷",
        PanelId.Plan => "▦",
        PanelId.Ftp => "▲",
        _ => "◈",
    };

    public static string PacePerMile(double speedMps)
    {
        if (speedMps <= 0) return "—";
        var total = (int)Math.Round(1609.344 / speedMps);
        return $"{total / 60:00}:{total % 60:00}";
    }

    public static string Elapsed(double interval)
    {
        var total = (int)interval;
        int h = total / 3600, m = total % 3600 / 60, s = total % 60;
        return h > 0 ? $"{h}:{m:00}:{s:00}" : $"{m:00}:{s:00}";
    }

    public static PanelContent? Content(PanelId id, SensorSnapshot s, ErgReadout erg, DistanceUnits units, StepSound sound, ClockPeek peek, ManualClock clock)
    {
        var content = SensorContent(id, s, erg, units, sound, peek);
        // With no movement sensor, the Elapsed and Engine panes both carry the key, so the clock
        // can be started and paused from whichever one the athlete keeps on screen.
        if (content != null && s.WorkoutActive && s.ManualClock && id is PanelId.Workout or PanelId.Engine)
        {
            content = content with
            {
                Segments = new PanelSegments(new[] { s.ManualRunning ? "PAUSE" : "START" }, s.ManualRunning ? -1 : 0, _ => clock.Toggle()),
            };
        }
        return content;
    }

    private static PanelContent? SensorContent(PanelId id, SensorSnapshot s, ErgReadout erg, DistanceUnits units, StepSound sound, ClockPeek peek)
    {
        // A plan that hides its clock keeps what's left of the step and of the plan out of
        // sight until it is done, unless SHOW is held. The step itself always shows.
        var hidden = s.PlanActive && s.PlanHideClock && !s.PlanFinished && !peek.Held;
        switch (id)
        {
            case PanelId.Pace:
                return s.HasPace ? new PanelContent("Pace", PacePerMile(s.SpeedMps)) { Unit = "/mi" } : null;
            case PanelId.Mileage:
            {
                // Shown while treadmill data flows, and kept through a dropped link mid-workout.
                if (!s.HasDistance && !(s.WorkoutActive && s.WorkoutMode == WorkoutMode.Running)) return null;
                var value = s.DistanceMeters / (units.Km ? 1000 : 1609.344);
                return new PanelContent("Distance", value.ToString("0.00"))
                {
                    Unit = units.Km ? "km" : "mi",
                    Detail = s.DistanceFromMachine ? "from treadmill" : "calculated from pace",
                    Segments = new PanelSegments(new[] { "MI", "KM" }, units.Km ? 1 : 0, index => units.SetKm(index == 1)),
                };
            }
            case PanelId.Incline:
                return s.HasIncline ? new PanelContent("Incline", s.InclinePercent.ToString("0.0")) { Unit = "%" } : null;
            case PanelId.Power:
                return s.HasPower ? new PanelContent("Power · 3s", s.PowerDisplayWatts.ToString("0")) { Unit = "W" } : null;
            case PanelId.Cadence:
                return s.HasCadence ? new PanelContent("Cadence", s.CadenceRpm.ToString("0")) { Unit = "rpm" } : null;
            case PanelId.HeartRate:
                return s.HasHeartRate ? new PanelContent("Heart rate", s.HeartRateBpm.ToString("0")) { Unit = "bpm" } : null;
            case PanelId.Workout:
            {
                // Elapsed time for every sport; distance lives in its own panel.
                if (!s.WorkoutActive) return null;
                var value = Elapsed(s.WorkoutElapsed);
                // No plan: the second line is the other clock — working time.
                if (!s.PlanActive) return new PanelContent("Elapsed", value) { Detail = $"{Elapsed(s.WorkoutEngineElapsed)} working" };
                // With a plan, this pane locates the athlete in the whole session, plus a
                // countdown of the current step. The plan pane owns the step's target.
                var ordinal = $"{s.PlanStepIndex + 1}/{s.PlanStepCount}";
                if (s.PlanFinished) return new PanelContent("Elapsed", value) { Detail = $"plan done · {ordinal}", Progress = 1 };
                if (hidden) return new PanelContent("Elapsed", value) { Detail = $"step {ordinal} · clock hidden" };
                return new PanelContent("Elapsed", value)
                {
                    Detail = $"step {ordinal} · {Elapsed(s.PlanRemainingOverall)} left overall",
                    Progress = s.PlanOverallFraction,
                    // Plan time is engine time, so the countdown freezes with the engine; the
                    // label says so rather than leaving a stopped clock to look broken.
                    Clock = PlanStepClock(s),
                };
            }
            case PanelId.Engine:
                // Created by starting a workout; the unit slot doubles as the run/hold state.
                return s.WorkoutActive ? new PanelContent("Engine", Elapsed(s.WorkoutEngineElapsed)) { Unit = s.EngineRunning ? "live" : "hold" } : null;
            case PanelId.Plan:
            {
                if (!s.WorkoutActive || !s.PlanActive || s.WorkoutMode is not WorkoutMode mode) return null;
                // Plans are bike or run only, so a mock swim never has one.
                if (mode == WorkoutMode.MockSwim) return null;
                var ordinal = $"{s.PlanStepIndex + 1}/{s.PlanStepCount}";
                var steps = PlanStepsSection(s, mode);
                var chime = new PanelSegments(new[] { "SOUND" }, sound.On ? 0 : -1, _ => sound.Toggle());
                if (s.PlanFinished) return new PanelContent("Plan · done", "DONE") { Detail = s.PlanName, Progress = 1, Segments = chime, Sections = steps };
                var step = s.PlanStepName.Length == 0 ? "Step" : s.PlanStepName;
                string Target(double value) => mode == WorkoutMode.Biking ? $"{Math.Round(value)} W" : $"{PacePerMile(value)} /mi";
                // A step with no target is ridden by feel: there is no number to show or to hold.
                bool Open(int index) => index < s.PlanSteps.Length && s.PlanSteps[index].Open;
                var open = Open(s.PlanStepIndex);
                var detail = Open(s.PlanStepIndex + 1) ? "next by feel" : s.PlanNextTarget is double next ? $"next {Target(next)}" : "last step";
                return new PanelContent($"{step} · {ordinal}", open ? "FEEL" : mode == WorkoutMode.Biking ? s.PlanTarget.ToString("0") : PacePerMile(s.PlanTarget))
                {
                    Unit = open ? "" : mode == WorkoutMode.Biking ? "W" : "/mi",
                    Detail = detail,
                    Progress = hidden ? null : s.PlanStepFraction,
                    // The step's time (or distance) left beside the target. It freezes with the
                    // engine, and the label says so rather than leaving a stopped clock to look broken.
                    Clock = hidden ? null : PlanStepClock(s),
                    Segments = chime,
                    // Held, not toggled: the clock is back only while the key is down.
                    Peek = s.PlanHideClock ? peek : null,
                    Sections = steps,
                };
            }
            case PanelId.Ftp:
            {
                // Appears with the first FTP test result and stays until the app quits.
                if (s.FtpResult is not FtpEstimate ftp) return null;
                var window = ftp.WindowSeconds >= 60 ? $"{ftp.WindowSeconds / 60} min" : $"{ftp.WindowSeconds} s";
                return new PanelContent("FTP", ftp.FtpWatts.ToString())
                {
                    Unit = "W",
                    Detail = $"{Math.Round(ftp.Factor * 100)}% of {Math.Round(ftp.BestWatts)} W best {window}",
                };
            }
            default:
                // A run has no ERG panel. With no workout running it shows the gears alone.
                if (!erg.Available || (s.WorkoutActive && s.WorkoutMode != WorkoutMode.Biking)) return null;
                // ERG off: the trainer rides like a road and the gears set how hard.
                if (!erg.Engaged && erg.Gear is int gear)
                    return new PanelContent("Erg off · gear", gear.ToString())
                    {
                        Unit = $"of {TrainpaneMethods.VirtualGearCount()}",
                        Detail = "− / = or ride shifters",
                        // ERG holds watts for a workout, so it can only be switched on during one.
                        Toggle = s.WorkoutActive ? new PanelToggle(false, erg.OnToggle) : null,
                        Nudge = new PanelNudge(() => erg.OnShift(-1), () => erg.OnShift(1)),
                    };
                if (!s.WorkoutActive) return null;
                return new PanelContent("Erg", erg.Engaged ? erg.TargetWatts.ToString() : "OFF")
                {
                    Unit = erg.Engaged ? "W" : "",
                    // With a plan, −/+ move its targets; the detail says by how much.
                    Detail = erg.Engaged && !erg.Manual ? (erg.Offset == 0 ? "plan" : $"plan {erg.Offset:+0;-0} W") : "",
                    Toggle = new PanelToggle(erg.Engaged, erg.OnToggle),
                    Nudge = erg.Engaged ? new PanelNudge(() => erg.OnAdjust(-5), () => erg.OnAdjust(5)) : null,
                };
        }
    }

    /// <summary>What's left of the current step: distance for a step measured by distance (in metres when the plan gave it in metres, else miles), else time.</summary>
    private static PanelClock PlanStepClock(SensorSnapshot s)
    {
        var inMeters = s.PlanStepIndex < s.PlanSteps.Length && s.PlanSteps[s.PlanStepIndex].InMeters;
        return new(
            s.EngineRunning ? "step left" : "step · hold",
            s.PlanRemainingMeters is double meters
                ? inMeters ? meters.ToString("0", CultureInfo.InvariantCulture) + " m" : (meters / Miles.MetersPerMile).ToString("0.00", CultureInfo.InvariantCulture) + " mi"
                : Elapsed(s.PlanRemaining));
    }

    /// <summary>The whole plan as a dropdown: every step with its length and target, done steps marked and the current one lit.</summary>
    private static PanelSection[] PlanStepsSection(SensorSnapshot s, WorkoutMode mode)
    {
        if (s.PlanSteps.Length == 0) return Array.Empty<PanelSection>();
        string Target(double value) => mode == WorkoutMode.Biking ? Math.Round(value).ToString("0") : PacePerMile(value);
        var unit = mode == WorkoutMode.Biking ? "W" : "/mi";
        var rows = s.PlanSteps.Select((step, index) =>
        {
            var targets = step.Open ? "by feel"
                : step.StartValue == step.EndValue ? $"{Target(step.StartValue)} {unit}"
                : $"{Target(step.StartValue)}→{Target(step.EndValue)} {unit}";
            var state = s.PlanFinished || index < s.PlanStepIndex ? SectionRowState.Done
                : index == s.PlanStepIndex ? SectionRowState.Current : SectionRowState.Plain;
            return new PanelSectionRow(index, step.Name ?? $"Step {index + 1}", $"{(step.UntilMeters is double until ? "to " + Miles.Format(until / Miles.MetersPerMile) + " mi" : step.DistanceMeters is double meters ? step.InMeters ? Meters.Format(meters) + " m" : Miles.Format(meters / Miles.MetersPerMile) + " mi" : Elapsed(step.Duration))} · {targets}", state);
        }).ToArray();
        var summary = s.PlanFinished ? "done" : $"{s.PlanStepIndex + 1}/{s.PlanStepCount}";
        return new[] { new PanelSection("steps", "Steps", summary, rows) };
    }
}
