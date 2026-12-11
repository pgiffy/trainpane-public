using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using uniffi.trainpane;

namespace Trainpane;

/// <summary>The latest readings plus the workout and plan state the panels show.</summary>
sealed class SensorSnapshot
{
    public double SpeedMps;
    /// <summary>
    /// The one distance readout. During a workout it counts from the workout's start;
    /// otherwise from when the link came up — never the treadmill's lifetime total.
    /// </summary>
    public double DistanceMeters;
    /// <summary>True when distance is the treadmill's FTMS total, false when integrated from speed.</summary>
    public bool DistanceFromMachine;
    public double CadenceRpm;
    public double PowerWatts;
    /// <summary>What the Power panel shows: the mean of the last 3 seconds (PowerSmoother). Everything else — ERG, the engine clock, the recording — reads PowerWatts.</summary>
    public double PowerDisplayWatts;
    public double InclinePercent;
    public double HeartRateBpm;
    public bool HasPace, HasIncline, HasPower, HasCadence, HasDistance, HasHeartRate;
    public bool WorkoutActive;
    public WorkoutMode? WorkoutMode;
    public double WorkoutElapsed;
    /// <summary>
    /// Time the athlete was actually working: accumulates only while pace (running),
    /// power (biking) or heart rate (mock swim) is live and non-zero.
    /// </summary>
    public double WorkoutEngineElapsed;
    /// <summary>When the current workout started, so the Landscape panel draws the same hills for the whole workout.</summary>
    public DateTimeOffset? WorkoutStartedAt;
    /// <summary>How far the workout has travelled through the Landscape scenery. Display only.</summary>
    public double WorkoutLandscapeMeters;
    public bool EngineRunning;
    /// <summary>No movement sensor for the workout's mode (pace for a run, power for a ride, heart rate for a mock swim), so the athlete starts and pauses the clock by hand instead.</summary>
    public bool ManualClock;
    /// <summary>With ManualClock: whether the athlete has the clock running.</summary>
    public bool ManualRunning;
    /// <summary>Plan readout. Every field is derived from engine time and the workout's distance, so the plan parks with the engine.</summary>
    public bool PlanActive;
    public string PlanName = "";
    public string PlanStepName = "";
    public int PlanStepIndex;
    public int PlanStepCount;
    /// <summary>Watts for a ride, metres per second for a run.</summary>
    public double PlanTarget;
    public double? PlanNextTarget;
    public double PlanRemaining;
    /// <summary>Metres left in a step measured by distance; null for a timed step.</summary>
    public double? PlanRemainingMeters;
    public double PlanStepFraction;
    public bool PlanFinished;
    /// <summary>The plan's hideClock: the panes keep its time and distance left out of sight until it is done, except while the athlete holds the Plan pane's SHOW key.</summary>
    public bool PlanHideClock;
    /// <summary>Engine seconds left in the whole plan (distance steps at their own pace) and how far through it the athlete is.</summary>
    public double PlanRemainingOverall;
    public double PlanOverallFraction;
    /// <summary>Every step of the plan, repeats expanded, for the Plan pane's step list.</summary>
    public PlanStep[] PlanSteps = Array.Empty<PlanStep>();
    /// <summary>The latest FTP test result, for the FTP panel. Kept until the app quits: another workout or a lost link does not clear it.</summary>
    public FtpEstimate? FtpResult;
}

/// <summary>A Bluetooth LE device the app has seen, keyed by its address.</summary>
sealed class Peripheral
{
    public Peripheral(ulong address, string? name)
    {
        Address = address;
        Name = name;
    }

    public ulong Address { get; }
    public string? Name { get; set; }
    public string ShortId => Address.ToString("X12")[..8];
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "Unnamed device" : Name!;
}

/// <summary>
/// Owns the Bluetooth links, the workout clock, the recording and the plan; the window
/// reads <see cref="Snapshot"/>. Everything platform-independent — decoding, plans, ERG
/// decisions, distance, recording — is the Rust core's. Runs on the UI thread: Bluetooth
/// callbacks are marshalled onto it in SensorStore.Ble.cs.
/// </summary>
sealed partial class SensorStore
{
    public SensorSnapshot Snapshot { get; } = new();

    /// <summary>Raised on the UI thread whenever anything the window shows may have changed.</summary>
    public event Action? Changed;

    private string status = "Bluetooth starting…";
    /// <summary>Every connection state change passes through here, so it puts the story in the session log.</summary>
    public string Status
    {
        get => status;
        set
        {
            if (status == value) return;
            status = value;
            SessionLog.Shared.Info("status", value);
            NotifyChanged();
        }
    }

    public List<Peripheral> Peripherals { get; } = new();
    /// <summary>Devices Windows already had a link to when the last scan started.</summary>
    public HashSet<ulong> SystemConnected { get; } = new();
    /// <summary>Every peripheral this app currently holds a link to: several at once is normal.</summary>
    public HashSet<ulong> ConnectedIds { get; } = new();

    public bool ErgAvailable { get; private set; }
    private string ergStatus = "Connect a trainer to enable ERG";
    /// <summary>Trainer control-point progress and responses. Not shown; it exists for the session log.</summary>
    public string ErgStatus
    {
        get => ergStatus;
        private set
        {
            if (ergStatus == value) return;
            ergStatus = value;
            SessionLog.Shared.Info("erg", value);
        }
    }
    public bool ErgEngaged { get; private set; }
    public int ErgTargetWatts { get; private set; } = 150;
    /// <summary>The rider's −/+ on a plan's ERG targets, for the rest of the workout.</summary>
    public int ErgOffsetWatts { get; private set; }
    /// <summary>The virtual gear, 1…VirtualGearCount(), used while ERG is off on a ride (see core/src/gearing.rs). Each ride starts in the default gear.</summary>
    public int Gear { get; private set; } = TrainpaneMethods.VirtualGearDefault();
    /// <summary>The trainer's own wheel speed from Indoor Bike Data, which the gear's grade depends on.</summary>
    private double? trainerSpeedMps;
    /// <summary>The grade last sent in simulation mode; null while the trainer isn't being geared.</summary>
    private double? simGrade;
    private double simSentAt = double.NegativeInfinity;

    /// <summary>What each device is and how the workout used it, for equipment reports.</summary>
    public EquipmentLog Equipment { get; } = new();
    /// <summary>The default Bluetooth adapter's name, for equipment reports: the Windows stack differs by adapter.</summary>
    public string? BluetoothAdapterName { get; private set; }
    public const string ShareEquipmentKey = "shareEquipmentReports";

    /// <summary>The equipment log's key for a device.</summary>
    public static string EquipmentId(Peripheral peripheral) => peripheral.Address.ToString("X12");

    /// <summary>The report for the workout that just ended, or null when sharing is off or the workout used no device.</summary>
    public string? EquipmentReport(EquipmentVerdict[] verdicts)
    {
        if (!Settings.GetBool(ShareEquipmentKey)) return null;
        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        return Equipment.ReportJson(verdicts, new EquipmentContext(
            version == null ? "dev" : $"{version.Major}.{version.Minor}.{version.Build}",
            $"Windows {Environment.OSVersion.Version}",
            BluetoothAdapterName));
    }

    /// <summary><c>Wahoo Fitness · KICKR CORE · fw 4.2.1</c>, from the Device Information service.</summary>
    public string? DeviceDetail(Peripheral peripheral)
    {
        if (Equipment.Device(EquipmentId(peripheral)) is not EquipmentDevice info) return null;
        var parts = new[] { info.Manufacturer, info.Model, info.Firmware is string fw ? $"fw {fw}" : null }.Where(p => p != null).ToArray();
        return parts.Length == 0 ? null : string.Join(" · ", parts);
    }

    /// <summary>The finished workout waiting to be pushed, if any.</summary>
    public WorkoutRecording? PendingPush { get; private set; }
    private string pushStatus = "";
    public string PushStatus
    {
        get => pushStatus;
        set
        {
            if (pushStatus == value) return;
            pushStatus = value;
            if (value.Length > 0) SessionLog.Shared.Info("push", value);
            NotifyChanged();
        }
    }

    /// <summary>The plan driving the running workout, if one was started from a file.</summary>
    public WorkoutPlan? Plan { get; private set; }
    /// <summary>Chime when the plan moves to its next step, and when it finishes. Remembered; on unless turned off from the plan pane.</summary>
    public bool StepSound
    {
        get => Settings.GetBool("planStepSound", true);
        set { Settings.Set("planStepSound", value); NotifyChanged(); }
    }
    /// <summary>The step last chimed for (the step count once finished); null until the plan's first update.</summary>
    private int? chimedStep;
    /// <summary>Some plan ran during this workout, even if it was left for a free ride.</summary>
    private bool workoutFollowedPlan;
    /// <summary>Steering from a paired Zwift Ride: −1 left, 0 straight, 1 right.</summary>
    public sbyte RideSteer { get; private set; }
    /// <summary>Counts presses of the Zwift Ride's autopilot button (Y), for the Territory panel to toggle autopilot on each change.</summary>
    public int RideAutopilotPresses { get; private set; }
    /// <summary>Buttons last reported held by each Zwift controller, so a press counts once and only changes are logged.</summary>
    private readonly Dictionary<ulong, uint> ridePressed = new();
    /// <summary>Zwift controllers connected: with a left and a right one, the side picks the shift direction (ZwiftRideShift).</summary>
    private readonly HashSet<ulong> rideControllers = new();
    /// <summary>Set when a ramp test is over, so the FTP dialog opens with the result; cleared when it closes.</summary>
    public FtpEstimate? FtpPrompt { get; private set; }
    /// <summary>Watches a running ramp test for the rider giving up; null for any other workout.</summary>
    private RampTestWatch? rampWatch;
    private readonly PowerSmoother powerSmoother = new();
    /// <summary>When a heart rate last arrived, from a strap or a machine (monotonic seconds).</summary>
    private double? lastHeartRate;
    /// <summary>Keeps the power and heart-rate readouts honest when no workout is ticking.</summary>
    private readonly DispatcherTimer readoutTimer;

    /// <summary>Machine total or integrated speed, counted from the workout's start.</summary>
    private readonly DistanceTracker distance = new();
    private readonly LandscapeTravel landscapeTravel = new();
    /// <summary>Decides what the running plan writes to the trainer.</summary>
    private readonly PlanErgDriver planErg = new();
    /// <summary>
    /// Manual override from the ERG panel's toggle: null means the plan drives ERG exactly
    /// as the file wrote it; true/false pin it until the workout stops or the toggle is pressed again.
    /// </summary>
    private bool? ergManualOverride;
    private DateTimeOffset? workoutStartDate;
    private double? workoutLastTick;
    private readonly DispatcherTimer workoutTimer;
    /// <summary>When a decoded reading last arrived, from any transport (monotonic seconds).</summary>
    private double? lastTelemetry;
    /// <summary>When treadmill data last arrived. A KICKR RUN also reports as a footpod, on a distance counter of its own; while the treadmill talks, the footpod only adds cadence.</summary>
    private double? lastTreadmillData;
    private bool loggedFootpodSkip;
    private WorkoutRecording? recording;
    private double? recordingLastSample;
    /// <summary>Readings older than this count as no signal, so engine time pauses.</summary>
    private const double TelemetryTimeout = 3;
    /// <summary>
    /// When each movement signal last arrived (monotonic seconds). A mode whose signal has been
    /// silent this long has no movement sensor, and its clock goes manual. Longer than the
    /// telemetry timeout, so a footpod that goes quiet while the athlete stands still keeps control.
    /// </summary>
    private double? lastPaceSignal, lastPowerSignal, lastPulseSignal;
    private const double MovementSensorTimeout = 10;
    private readonly Dispatcher dispatcher;
    private bool changePending;

    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    /// <summary>Seconds on a monotonic clock.</summary>
    public static double Now => Clock.Elapsed.TotalSeconds;

    public SensorStore(Dispatcher dispatcher)
    {
        this.dispatcher = dispatcher;
        workoutTimer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher) { Interval = TimeSpan.FromSeconds(0.5) };
        workoutTimer.Tick += (_, _) => TickWorkout();
        readoutTimer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher) { Interval = TimeSpan.FromSeconds(0.5) };
        readoutTimer.Tick += (_, _) => RefreshReadouts();
        readoutTimer.Start();
    }

    /// <summary>Coalesces bursts of packets into one repaint.</summary>
    public void NotifyChanged()
    {
        if (changePending) return;
        changePending = true;
        dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            changePending = false;
            Changed?.Invoke();
        });
    }

    /// <summary>Discovered peripherals with how each relates to this app: ours, then held elsewhere, then the rest.</summary>
    public IEnumerable<(Peripheral Peripheral, DeviceLink Link)> ListedDevices =>
        Peripherals
            .Select(p => (p, ConnectedIds.Contains(p.Address) ? DeviceLink.Mine
                : SystemConnected.Contains(p.Address) ? DeviceLink.HeldByOther : DeviceLink.Available))
            .OrderBy(entry => (int)DeviceLink.Mine - (int)entry.Item2)
            .ThenBy(entry => entry.p.Name ?? "", StringComparer.CurrentCultureIgnoreCase);

    /// <summary>Full names of the devices this app is connected to, for feedback emails.</summary>
    public string[] ConnectedDeviceNames =>
        ListedDevices.Where(entry => entry.Link == DeviceLink.Mine).Select(entry => entry.Peripheral.DisplayName).ToArray();

    /// <summary>
    /// Clears every live sensor reading and its panel flag, leaving the workout and plan
    /// untouched, so a dropped link's panels disappear instead of freezing on the last value.
    /// </summary>
    private void ResetTelemetry()
    {
        var s = Snapshot;
        s.HasPace = s.HasIncline = s.HasPower = s.HasCadence = s.HasHeartRate = s.HasDistance = false;
        s.SpeedMps = s.InclinePercent = s.PowerWatts = s.PowerDisplayWatts = s.CadenceRpm = s.HeartRateBpm = 0;
        powerSmoother.Reset();
        lastHeartRate = null;
        // A workout keeps its distance through a dropped link; otherwise it clears.
        s.DistanceMeters = distance.LinkLost(s.WorkoutActive);
        lastTelemetry = null;
        lastPaceSignal = lastPowerSignal = lastPulseSignal = null;
    }

    /// <summary>Updates the distance readout from one packet: the machine's total when it has one, else integrated speed.</summary>
    private void TrackDistance(double? machineMeters)
    {
        var reading = distance.Track(Now, Snapshot.SpeedMps, machineMeters);
        Snapshot.DistanceMeters = reading.Meters;
        Snapshot.DistanceFromMachine = reading.FromMachine;
        Snapshot.HasDistance = true;
    }

    public void StartWorkout(WorkoutMode mode)
    {
        // A new workout starts with the trainer released: a run must never inherit a hold,
        // and a ride (or plan) engages ERG afresh on its own terms.
        ReleaseErg("ERG off");
        // A ride keeps the gears the rider was already in; anything else flattens the trainer.
        if (mode != WorkoutMode.Biking) EndGearing();
        var s = Snapshot;
        s.WorkoutMode = mode;
        s.WorkoutActive = true;
        KeepAwake.WorkoutRunning = true;
        s.WorkoutElapsed = 0;
        s.WorkoutEngineElapsed = 0;
        s.EngineRunning = false;
        // With no sensor to say the athlete has started, the clock waits for START.
        s.ManualClock = !MovementSensorPresent(mode, Now);
        s.ManualRunning = false;
        distance.StartWorkout();
        s.DistanceMeters = 0;
        landscapeTravel.Reset();
        s.WorkoutLandscapeMeters = 0;
        Plan = null;
        workoutFollowedPlan = false;
        ClearPlanReadout();
        var start = DateTimeOffset.Now;
        workoutStartDate = start;
        s.WorkoutStartedAt = start;
        workoutLastTick = Now;
        var workoutId = Guid.NewGuid().ToString().ToLowerInvariant();
        recording = new WorkoutRecording(mode, start.ToUnixTimeMilliseconds() / 1000.0, (int)start.Offset.TotalSeconds, workoutId);
        recordingLastSample = null;
        Equipment.StartWorkout(workoutId, mode, Now);
#if PRO
        Usage.WorkoutStarted();
#endif
        SessionLog.Shared.Info("workout", $"Started {Label(mode)} ({workoutId})");
        PendingPush = null;
        PushStatus = "";
        workoutTimer.Stop();
        workoutTimer.Start();
        NotifyChanged();
    }

    /// <summary>
    /// Starts the workout a plan describes. The plan's sport picks the mode, and an ERG plan
    /// asks for trainer control once, up front; without control the plan still runs as a target display.
    /// During a workout the plan takes over from here instead, replacing any plan already running,
    /// and the recording carries on.
    /// </summary>
    public void StartWorkout(WorkoutPlan plan)
    {
        if (Snapshot.WorkoutActive)
        {
            if (!Fits(plan)) return;
            EndPlan();
        }
        else
        {
            StartWorkout(plan.Sport() == PlanSport.Bike ? WorkoutMode.Biking : WorkoutMode.Running);
        }
        Plan = plan;
        plan.Begin(Snapshot.WorkoutEngineElapsed, Snapshot.DistanceMeters);
        workoutFollowedPlan = true;
        // A test picked up partway keeps its result through a plan that isn't one.
        if (plan.FtpTest() is FtpTest test) recording?.SetFtpTest(test);
        rampWatch = plan.FtpTest() == FtpTest.Ramp ? new RampTestWatch() : null;
        chimedStep = null;
        Snapshot.PlanSteps = plan.Steps();
        ergManualOverride = null;
        planErg.ResetOffset();
        ErgOffsetWatts = 0;
        SessionLog.Shared.Info("workout", $"Following plan \"{plan.Name()}\"");
        if (plan.UsesErg()) RequestErgControl();
        NotifyChanged();
    }

    /// <summary>Whether the running workout can take up a plan: a ride a bike plan, a run a run plan, a mock swim neither. Anything fits with no workout running.</summary>
    public bool Fits(WorkoutPlan plan) =>
        !Snapshot.WorkoutActive || Snapshot.WorkoutMode == (plan.Sport() == PlanSport.Bike ? WorkoutMode.Biking : WorkoutMode.Running);

    /// <summary>Drops the plan and keeps the workout going as a free ride or run: the trainer is let go and the recording carries on.</summary>
    public void EndPlan()
    {
        if (Plan is not WorkoutPlan plan) return;
        ReleaseErg("Free ride — ERG released");
        SessionLog.Shared.Info("workout", $"Left plan \"{plan.Name()}\"");
        Plan = null;
        rampWatch = null;
        chimedStep = null;
        ergManualOverride = null;
        planErg.ResetOffset();
        ErgOffsetWatts = 0;
        ClearPlanReadout();
        NotifyChanged();
    }

    public void StopWorkout()
    {
        var s = Snapshot;
#if PRO
        // What the workout used, for usage data, before the plan and its readout go.
        var usedPlan = workoutFollowedPlan;
        var usedChime = usedPlan && StepSound;
        var usedMode = s.WorkoutMode;
        var usedSeconds = s.WorkoutElapsed;
#endif
        s.WorkoutActive = false;
        KeepAwake.WorkoutRunning = false;
        s.EngineRunning = false;
        s.ManualClock = s.ManualRunning = false;
        // Release the trainer before the plan goes away, while the link is still up.
        ReleaseErg("Workout stopped — ERG released");
        // The gears carry on with no workout: the next packet takes control and resends.
        simGrade = null;
        Plan = null;
        rampWatch = null;
        FtpPrompt = null;
        ergManualOverride = null;
        planErg.ResetOffset();
        ErgOffsetWatts = 0;
        linkWatch.WorkoutStopped();
        ClearPlanReadout();
        distance.EndWorkout();
        Equipment.EndWorkout(Now);
        if (workoutStartDate != null)
        {
            SessionLog.Shared.Info("workout",
                $"Stopped: {TrainpaneMethods.FormatClock((long)s.WorkoutElapsed)} elapsed, {TrainpaneMethods.FormatClock((long)s.WorkoutEngineElapsed)} working");
        }
        workoutStartDate = null;
        s.WorkoutStartedAt = null;
        workoutLastTick = null;
        workoutTimer.Stop();
        // Hand the finished recording to the push UI; an empty one is not worth offering.
        // Not one with no time on it either (no sensor ever spoke): Strava would refuse it.
        if (recording != null && !recording.IsEmpty() && recording.Payload().ElapsedTime > 0)
        {
            if (recording.FtpEstimate() is FtpEstimate ftp)
            {
                SessionLog.Shared.Info("workout", $"FTP test: {ftp.FtpWatts} W from {Math.Round(ftp.BestWatts)} W over {ftp.WindowSeconds} s");
                s.FtpResult = ftp;
            }
            PendingPush = recording;
            PushStatus = "Ready to push";
#if PRO
            if (usedMode is WorkoutMode mode) Usage.WorkoutEnded(mode, usedPlan, usedChime, usedSeconds);
#endif
        }
        recording = null;
        recordingLastSample = null;
        NotifyChanged();
    }

    public void DiscardPendingPush()
    {
        PendingPush = null;
        PushStatus = "";
        NotifyChanged();
    }

    private static string Label(WorkoutMode mode) => mode switch
    {
        WorkoutMode.Running => "run",
        WorkoutMode.Biking => "ride",
        _ => "mock swim",
    };

    /// <summary>Whether something reports the signal that tells this mode's athlete is moving.</summary>
    private bool MovementSensorPresent(WorkoutMode mode, double now)
    {
        var last = mode switch
        {
            WorkoutMode.Running => lastPaceSignal,
            WorkoutMode.Biking => lastPowerSignal,
            _ => lastPulseSignal,
        };
        return last is double seen && now - seen <= MovementSensorTimeout;
    }

    /// <summary>
    /// The START/PAUSE key a workout with no movement sensor shows. The time since the last
    /// tick is banked under the old state first, so the press takes effect at once.
    /// </summary>
    public void ToggleManualClock()
    {
        var s = Snapshot;
        if (!s.WorkoutActive || !s.ManualClock) return;
        var now = Now;
        if (s.EngineRunning && workoutLastTick is double last) s.WorkoutEngineElapsed += now - last;
        workoutLastTick = now;
        s.ManualRunning = !s.ManualRunning;
        s.EngineRunning = s.ManualRunning;
        SessionLog.Shared.Info("workout", s.ManualRunning ? "Manual clock started" : "Manual clock paused");
        UpdatePlan(now);
        NotifyChanged();
    }

    /// <summary>
    /// Engine time only advances while the athlete is working: telemetry has to be fresh
    /// and show movement — pace when running, power when biking, a live heart rate for a
    /// mock swim. A parked treadmill still streams packets, so both staleness and zero count.
    /// With no such sensor at all, the athlete's START/PAUSE key is the whole answer; a sensor
    /// turning up takes over from it.
    /// </summary>
    private bool EngineIsRunning(double now)
    {
        var s = Snapshot;
        if (s.WorkoutMode is not WorkoutMode mode) return false;
        var manual = !MovementSensorPresent(mode, now);
        if (manual != s.ManualClock)
        {
            s.ManualClock = manual;
            // Either way the clock holds until the new source says go.
            s.ManualRunning = false;
            SessionLog.Shared.Info("workout", manual ? "No movement sensor: clock is manual" : "Movement sensor found: clock follows it");
        }
        if (manual) return s.ManualRunning;
        if (lastTelemetry is not double last || now - last > TelemetryTimeout) return false;
        return mode switch
        {
            WorkoutMode.Running => s.HasPace && s.SpeedMps > 0,
            WorkoutMode.Biking => s.HasPower && s.PowerWatts > 0,
            _ => s.HasHeartRate && s.HeartRateBpm > 0,
        };
    }

    private void TickWorkout()
    {
        var s = Snapshot;
        if (!s.WorkoutActive || workoutStartDate is not DateTimeOffset start) return;
        var now = Now;
        s.WorkoutElapsed = (DateTimeOffset.Now - start).TotalSeconds;
        GiveUpOnExpiredLinks();
        var running = EngineIsRunning(now);
        s.EngineRunning = running;
        if (running && workoutLastTick is double last) s.WorkoutEngineElapsed += now - last;
        workoutLastTick = now;
        UpdateLandscapeTravel(now);
        UpdatePlan(now);
        UpdateGearing(now);
        // The tick runs at 2 Hz for a smooth clock; the recording only needs 1 Hz.
        if (recordingLastSample is not double sampled || now - sampled >= 1)
        {
            recording?.Append(new SampleInput(
                ElapsedSeconds: s.WorkoutElapsed,
                EngineSeconds: s.WorkoutEngineElapsed,
                DistanceMeters: s.DistanceMeters,
                SpeedMps: s.HasPace ? s.SpeedMps : null,
                PowerWatts: s.HasPower ? s.PowerWatts : null,
                HeartRateBpm: s.HasHeartRate ? s.HeartRateBpm : null,
                CadenceRpm: s.HasCadence ? s.CadenceRpm : null,
                InclinePercent: s.HasIncline ? s.InclinePercent : null,
                EngineRunning: s.EngineRunning));
            recordingLastSample = now;
        }
        NotifyChanged();
    }

    /// <summary>
    /// A run moves the scenery by the workout's own distance; a ride by power, but only while
    /// the engine runs, so a dropped power meter's last value does not keep the rider going.
    /// </summary>
    private void UpdateLandscapeTravel(double now)
    {
        var s = Snapshot;
        var running = s.WorkoutMode == WorkoutMode.Running;
        var biking = s.WorkoutMode == WorkoutMode.Biking;
        s.WorkoutLandscapeMeters = landscapeTravel.Update(new TravelInput(
            Now: now,
            DistanceMeters: running ? s.DistanceMeters : null,
            SpeedMps: running && s.HasPace ? s.SpeedMps : null,
            PowerWatts: biking && s.EngineRunning ? s.PowerWatts : null)).Meters;
    }

    /// <summary>The plan cursor is a pure function of engine time, so a held engine parks the plan with it.</summary>
    private void UpdatePlan(double now)
    {
        if (Plan is not WorkoutPlan plan) return;
        var s = Snapshot;
        var cursor = plan.Cursor(s.WorkoutEngineElapsed, s.DistanceMeters);
        s.PlanActive = true;
        s.PlanName = plan.Name();
        s.PlanStepName = cursor.Step.Name ?? "";
        s.PlanStepIndex = (int)cursor.StepIndex;
        s.PlanStepCount = (int)cursor.StepCount;
        s.PlanTarget = cursor.Target;
        s.PlanNextTarget = cursor.NextTarget;
        s.PlanRemaining = cursor.RemainingInStep;
        s.PlanRemainingMeters = cursor.RemainingMeters;
        s.PlanStepFraction = cursor.FractionThroughStep;
        s.PlanFinished = cursor.Finished;
        s.PlanHideClock = plan.HideClock();
        s.PlanRemainingOverall = cursor.RemainingInPlan;
        s.PlanOverallFraction = cursor.FractionThroughPlan;
        var reached = cursor.Finished ? (int)cursor.StepCount : (int)cursor.StepIndex;
        if (chimedStep is int chimed && reached != chimed && StepSound) System.Media.SystemSounds.Asterisk.Play();
        chimedStep = reached;
        if (rampWatch != null && rampWatch.Update(now, cursor, s.HasPower ? s.PowerWatts : null) && recording?.FtpEstimate() is FtpEstimate ftp)
        {
            SessionLog.Shared.Info("workout", $"Ramp test over: {ftp.FtpWatts} W FTP");
            s.FtpResult = ftp;
            FtpPrompt = ftp;
        }
        Apply(planErg.Action(cursor, plan.Sport(), s.EngineRunning, ergManualOverride, now));
    }

    /// <summary>Carries out what the plan decided. A Stop with nothing to write to is skipped.</summary>
    private void Apply(ErgAction action)
    {
        switch (action)
        {
            case ErgAction.SetTarget target:
                ErgEngaged = true;
                SetTargetPower(target.Watts);
                break;
            case ErgAction.Release release:
                ErgEngaged = false;
                if (!HasControlPoint) return;
                Send(TrainpaneMethods.EncodeStop());
                ErgStatus = release.Reason;
                break;
        }
    }

    /// <summary>Lets go of the trainer whoever is holding it — the plan or a manual toggle.</summary>
    private void ReleaseErg(string reason)
    {
        Apply(planErg.Release(reason));
        if (ErgEngaged)
        {
            StopErg();
            ErgStatus = reason;
        }
    }

    private void ClearPlanReadout()
    {
        var s = Snapshot;
        s.PlanActive = false;
        s.PlanName = "";
        s.PlanStepName = "";
        s.PlanStepIndex = 0;
        s.PlanStepCount = 0;
        s.PlanTarget = 0;
        s.PlanNextTarget = null;
        s.PlanRemaining = 0;
        s.PlanRemainingMeters = null;
        s.PlanStepFraction = 0;
        s.PlanFinished = false;
        s.PlanHideClock = false;
        s.PlanRemainingOverall = 0;
        s.PlanOverallFraction = 0;
        s.PlanSteps = Array.Empty<PlanStep>();
    }

    /// <summary>Sends the finished workout to the webhook in push.json.</summary>
    public async void PushPendingWorkout()
    {
        if (PendingPush is not WorkoutRecording pending) return;
        if (PushConfig.Load() is not PushConfig config)
        {
            PushStatus = WorkoutPushClient.NotConfiguredMessage;
            return;
        }
        var payload = pending.Payload();
        PushStatus = $"Sending {payload.Samples.Length} samples…";
        try
        {
            PushStatus = await new WorkoutPushClient(config).Send(payload);
            PendingPush = null;
            NotifyChanged();
        }
        catch (Exception error)
        {
            PushStatus = error.Message;
            SessionLog.Shared.Error("push", $"Push failed: {error.Message}");
        }
    }

    /// <summary>A packet the core rejects is dropped here; the core has already logged it with its bytes.</summary>
    private void Consume(byte[] bytes, Guid characteristic, Peripheral from)
    {
        var s = Snapshot;
        var now = Now;
        var id = EquipmentId(from);
        void Used(EquipmentRole role) => Equipment.Reading(id, role, now);
        try
        {
            if (characteristic == BleUuid.TreadmillData)
            {
                var reading = TrainpaneMethods.DecodeTreadmillData(bytes);
                lastTelemetry = Now;
                lastTreadmillData = lastTelemetry;
                // Speed and incline keep their panels even when a packet leaves them out.
                s.SpeedMps = reading.SpeedMps ?? 0; s.HasPace = true;
                lastPaceSignal = lastTelemetry;
                s.InclinePercent = reading.InclinePercent ?? 0; s.HasIncline = true;
                TrackDistance(reading.DistanceMeters);
                Used(EquipmentRole.Speed);
                Used(EquipmentRole.Incline);
                if (reading.DistanceMeters != null) Used(EquipmentRole.Distance);
                if (reading.PowerWatts is double watts && watts != 0) { SetPower(watts); Used(EquipmentRole.Power); }
                if (reading.HeartRateBpm is double bpm && bpm != 0) { SetHeartRate(bpm); Used(EquipmentRole.HeartRate); }
            }
            else if (characteristic == BleUuid.IndoorBikeData)
            {
                // Power, cadence and heart rate. Its speed is the bike's own estimate and
                // would show as running pace, so it's left out.
                var reading = TrainpaneMethods.DecodeIndoorBikeData(bytes);
                lastTelemetry = Now;
                trainerSpeedMps = reading.SpeedMps;
                // With no workout running nothing ticks, so each packet keeps the gears current.
                if (!s.WorkoutActive) UpdateGearing(Now);
                if (reading.PowerWatts is double watts) { SetPower(watts); Used(EquipmentRole.Power); }
                if (reading.CadenceRpm is double rpm) { s.CadenceRpm = rpm; s.HasCadence = true; Used(EquipmentRole.Cadence); }
                if (reading.HeartRateBpm is double bpm && bpm != 0) { SetHeartRate(bpm); Used(EquipmentRole.HeartRate); }
            }
            else if (characteristic == BleUuid.RunningMeasurement)
            {
                // A footpod: pace and distance for a run on a treadmill that sends neither.
                var reading = TrainpaneMethods.DecodeRunningSpeedCadence(bytes);
                lastTelemetry = Now;
                if (reading.CadenceSpm != 0) { s.CadenceRpm = reading.CadenceSpm; s.HasCadence = true; Used(EquipmentRole.Cadence); }
                // Two distance counters in one readout would fight, so the treadmill's wins.
                if (lastTreadmillData is double treadmill && Now - treadmill < TelemetryTimeout)
                {
                    if (!loggedFootpodSkip)
                    {
                        loggedFootpodSkip = true;
                        SessionLog.Shared.Info("ble", "Treadmill data present: footpod pace and distance ignored, cadence kept");
                    }
                }
                else
                {
                    s.SpeedMps = reading.SpeedMps; s.HasPace = true;
                    lastPaceSignal = lastTelemetry;
                    TrackDistance(reading.DistanceMeters);
                    Used(EquipmentRole.Footpod);
                }
            }
            else if (characteristic == BleUuid.HeartRateMeasurement)
            {
                var reading = TrainpaneMethods.DecodeHeartRate(bytes);
                lastTelemetry = Now;
                SetHeartRate(reading.Bpm);
                Used(EquipmentRole.HeartRate);
            }
            else if (characteristic == BleUuid.CyclingPowerMeasurement)
            {
                var reading = TrainpaneMethods.DecodeCyclingPower(bytes);
                lastTelemetry = Now;
                SetPower(reading.PowerWatts);
                Used(EquipmentRole.Power);
            }
            else if (characteristic == BleUuid.CyclingSpeedMeasurement)
            {
                var reading = TrainpaneMethods.DecodeCyclingCadence(bytes);
                lastTelemetry = Now;
                if (reading.CadenceRpm is double rpm && rpm != 0) { s.CadenceRpm = rpm; s.HasCadence = true; Used(EquipmentRole.Cadence); }
            }
            else
            {
                return;
            }
        }
        catch (DecodeException)
        {
            return;
        }
        NotifyChanged();
    }

    private void SetPower(double watts)
    {
        Snapshot.PowerWatts = watts;
        Snapshot.HasPower = true;
        lastPowerSignal = Now;
        powerSmoother.Add(Now, watts);
        Snapshot.PowerDisplayWatts = powerSmoother.Watts(Now);
    }

    /// <summary>A strap without skin contact already decodes to 0 (decode_heart_rate).</summary>
    private void SetHeartRate(double bpm)
    {
        Snapshot.HeartRateBpm = bpm;
        Snapshot.HasHeartRate = true;
        lastHeartRate = Now;
        lastPulseSignal = lastHeartRate;
    }

    /// <summary>
    /// Readings that stop arriving go to 0 rather than freezing on their last value: a strap
    /// taken off may simply go quiet, and the 3-second power average has to fall when a power meter does.
    /// </summary>
    private void RefreshReadouts()
    {
        var s = Snapshot;
        var changed = false;
        if (s.HasPower)
        {
            var watts = powerSmoother.Watts(Now);
            changed |= watts != s.PowerDisplayWatts;
            s.PowerDisplayWatts = watts;
        }
        if (lastHeartRate is double last && Now - last > TelemetryTimeout)
        {
            s.HeartRateBpm = 0;
            lastHeartRate = null;
            changed = true;
        }
        if (changed) NotifyChanged();
    }

    /// <summary>The FTP dialog closed: ride on without it.</summary>
    public void DismissFtpPrompt()
    {
        FtpPrompt = null;
        NotifyChanged();
    }

    /// <summary>One button-state message from a Zwift Ride; battery and keep-alive decode to nothing.</summary>
    private void ConsumeRideControls(byte[] bytes, Peripheral from)
    {
        if (TrainpaneMethods.DecodeZwiftRide(bytes) is not RideControls controls) return;
        Equipment.Reading(EquipmentId(from), EquipmentRole.Controls, Now);
        var previous = ridePressed.GetValueOrDefault(from.Address);
        if (controls.Pressed != previous)
        {
            if (TrainpaneMethods.ZwiftRideAutopilotPressed(previous, controls.Pressed)) RideAutopilotPresses++;
            var shift = TrainpaneMethods.ZwiftRideShift(previous, controls.Pressed, rideControllers.Count >= 2);
            if (shift != 0) ShiftGear(shift);
            ridePressed[from.Address] = controls.Pressed;
            SessionLog.Shared.Info("ble", $"Zwift Ride buttons 0x{controls.Pressed:X5} [{Hex(bytes)}]");
        }
        RideSteer = TrainpaneMethods.ZwiftRideSteer(controls);
    }

    /// <summary>Asks the trainer for control. ERG is marked engaged only once a target is written.</summary>
    public void RequestErgControl()
    {
        ErgStatus = "Requesting control…";
        Send(TrainpaneMethods.EncodeRequestControl());
    }

    public void SetTargetPower(int watts)
    {
        ErgStatus = $"Setting target to {watts} W…";
        ErgTargetWatts = watts;
#if PRO
        if (Snapshot.WorkoutActive) Usage.ErgWritten();
#endif
        if (controlLink != null) Equipment.ControlSent(EquipmentId(controlLink.Peripheral), EquipmentRole.Erg, Now);
        Send(TrainpaneMethods.EncodeSetTargetPower(watts));
        NotifyChanged();
    }

    public void StopErg()
    {
        ErgStatus = "Stopping ERG…";
        ErgEngaged = false;
        Send(TrainpaneMethods.EncodeStop());
        NotifyChanged();
    }

    /// <summary>
    /// On/off for the ERG panel. With no plan this is direct manual control; with an ERG plan
    /// a press sets the manual override, pausing the plan's hold (even mid-step) or forcing it
    /// on (even through a free-ride step). ERG is for riding only.
    /// </summary>
    public void ToggleErgEngaged()
    {
        if (!Snapshot.WorkoutActive || Snapshot.WorkoutMode != WorkoutMode.Biking) return;
        if (Plan is not WorkoutPlan plan)
        {
            if (ErgEngaged)
            {
                StopErg();
            }
            else
            {
                RequestErgControl();
                ErgEngaged = true;
                SetTargetPower(ErgTargetWatts);
            }
            return;
        }
        ergManualOverride = !ErgEngaged;
        if (ergManualOverride == true) RequestErgControl();
        ApplyPlanErgNow(plan);
    }

    /// <summary>The plan's ERG decision straight away, rather than on the next tick.</summary>
    private void ApplyPlanErgNow(WorkoutPlan plan)
    {
        var cursor = plan.Cursor(Snapshot.WorkoutEngineElapsed, Snapshot.DistanceMeters);
        Apply(planErg.Action(cursor, plan.Sport(), Snapshot.EngineRunning, ergManualOverride, Now));
        NotifyChanged();
    }

    // MARK: Virtual gearing

    /// <summary>Trainer control and ERG off, on a ride or with no workout running: the gears drive the trainer instead.</summary>
    public bool GearingActive => (!Snapshot.WorkoutActive || Snapshot.WorkoutMode == WorkoutMode.Biking) && ErgAvailable && HasControlPoint && !ErgEngaged;

    /// <summary>Up (+1, harder) or down (−1, easier) a gear, from the Zwift Ride, the keyboard or the ERG panel.</summary>
    public void ShiftGear(int delta)
    {
        if (!GearingActive) return;
        var next = Math.Clamp(Gear + delta, 1, TrainpaneMethods.VirtualGearCount());
        if (next == Gear) return;
        Gear = next;
        UpdateGearing(Now, force: true);
        NotifyChanged();
    }

    /// <summary>Keeps the trainer on the grade the gear needs at its current wheel speed: sent at once on a shift, otherwise when it has moved by 0.1 % and at most once a second.</summary>
    private void UpdateGearing(double now, bool force = false)
    {
        if (!GearingActive)
        {
            // ERG took over (or the ride ended); it writes its own commands.
            simGrade = null;
            return;
        }
        var speed = trainerSpeedMps ?? TrainpaneMethods.VirtualSpeedMps(Snapshot.HasPower ? Snapshot.PowerWatts : 0);
        var grade = TrainpaneMethods.VirtualGearGrade((byte)Gear, speed);
        if (simGrade is double last && !force && (Math.Abs(grade - last) < 0.1 || now - simSentAt < 1)) return;
        if (simGrade == null)
        {
            Send(TrainpaneMethods.EncodeRequestControl());
            SessionLog.Shared.Info("erg", $"Virtual gearing on, gear {Gear}");
        }
#if PRO
        Usage.GearingWritten();
#endif
        if (controlLink != null) Equipment.ControlSent(EquipmentId(controlLink.Peripheral), EquipmentRole.Gearing, now);
        Send(TrainpaneMethods.EncodeSetSimulation(grade));
        simGrade = grade;
        simSentAt = now;
    }

    /// <summary>Leaves the trainer on a flat road when gearing gives way to a run.</summary>
    private void EndGearing()
    {
        if (simGrade == null) return;
        if (HasControlPoint) Send(TrainpaneMethods.EncodeSetSimulation(0));
        simGrade = null;
    }

    /// <summary>
    /// The ERG panel's −/+. With no plan it moves the target itself; with a plan holding the
    /// trainer it moves every target of the plan by that much, from now on.
    /// </summary>
    public void AdjustErgTarget(int delta)
    {
        if (!ErgEngaged) return;
        if (Plan is not WorkoutPlan plan)
        {
            SetTargetPower(Math.Max(ErgTargetWatts + delta, 0));
            return;
        }
        ErgOffsetWatts = planErg.AdjustOffset(delta);
        ApplyPlanErgNow(plan);
    }

    private void HandleControlResponse(byte[] bytes, Peripheral from)
    {
        var response = TrainpaneMethods.DecodeControlResponse(bytes);
        Equipment.ControlResponse(EquipmentId(from), response is ControlResult.Success, Now);
        ErgStatus = response switch
        {
            ControlResult.Success => "Trainer accepted command",
            ControlResult.NotSupported => "Command not supported",
            ControlResult.InvalidParameter => "Invalid parameter",
            ControlResult.OperationFailed => "Operation failed",
            ControlResult.ControlNotPermitted => "Control not permitted — request control first",
            ControlResult.Unexpected unexpected => $"Unexpected trainer response ({unexpected.Code})",
            _ => ErgStatus,
        };
        if (ErgStatus.StartsWith("Unexpected")) SessionLog.Shared.Warn("erg", $"Control point indication [{Hex(bytes)}]");
    }

    /// <summary>Short hex for the log, e.g. <c>0C 00 E8 03</c>.</summary>
    private static string Hex(byte[] bytes) => string.Join(" ", bytes.Select(b => b.ToString("X2")));
}
