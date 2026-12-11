using System;
using System.Runtime.InteropServices;

namespace Trainpane;

/// <summary>
/// Stops the display and the PC from idling to sleep while TrainPane is in front or a
/// workout is running (in overlay mode the app underneath is usually in front). Sleeping by
/// hand — the lid, the power button — still works.
/// </summary>
static class KeepAwake
{
    private static bool inFront;
    private static bool workoutRunning;
    private static bool active;

    public static bool InFront
    {
        set { inFront = value; Update(); }
    }

    public static bool WorkoutRunning
    {
        set { workoutRunning = value; Update(); }
    }

    [Flags]
    private enum ExecutionState : uint
    {
        SystemRequired = 0x00000001,
        DisplayRequired = 0x00000002,
        Continuous = 0x80000000,
    }

    [DllImport("kernel32.dll")]
    private static extern ExecutionState SetThreadExecutionState(ExecutionState state);

    /// <summary>Always called on the UI thread, which owns the request for as long as it lives.</summary>
    private static void Update()
    {
        var wanted = inFront || workoutRunning;
        if (wanted == active) return;
        active = wanted;
        SetThreadExecutionState(wanted
            ? ExecutionState.Continuous | ExecutionState.SystemRequired | ExecutionState.DisplayRequired
            : ExecutionState.Continuous);
        SessionLog.Shared.Info("app", wanted ? "Keeping the display awake" : "Display may sleep again");
    }
}
