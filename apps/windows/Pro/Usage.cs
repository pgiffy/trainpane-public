using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Threading;
using uniffi.trainpane;

namespace Trainpane;

/// <summary>
/// Usage data, only when the athlete opted in (Help → Share usage data, or the first-run
/// window). What can be counted is fixed in the core (core/src/usage.rs); this records into
/// it, keeps unsent counts on disk across launches, and sends them hourly to POST /api/usage
/// with a random install ID that isn't the account's. Safe from any thread: the session log
/// reports warnings from wherever they happen.
/// </summary>
static class Usage
{
    public const string EnabledKey = "shareUsageData";
    private const string InstallIdKey = "usageInstallId";
    private const string LastVersionKey = "usageLastVersion";

    private static readonly UsageLog Log = new();
    private static string PendingFile => Path.Combine(AppPaths.Config, "usage-pending.json");
    private static DispatcherTimer? sendTimer;

    /// <summary>Set by the main window: sending goes through its API client.</summary>
    public static AccountStore? Account { get; set; }

    public static bool Enabled => Settings.GetBool(EnabledKey);

    /// <summary>Turning it on makes the install ID; turning it off drops anything unsent.</summary>
    public static void SetEnabled(bool on)
    {
        Settings.Set(EnabledKey, on);
        if (on)
        {
            if (Settings.GetString(InstallIdKey).Length == 0) Settings.Set(InstallIdKey, Guid.NewGuid().ToString().ToLowerInvariant());
            SessionLog.Shared.Info("usage", "Usage data on");
        }
        else
        {
            Log.Clear();
            try { File.Delete(PendingFile); } catch { }
            SessionLog.Shared.Info("usage", "Usage data off");
        }
    }

    /// <summary>At launch: brings back what an earlier launch didn't send, counts the launch and any update since the last one, and starts the hourly send.</summary>
    public static void Start()
    {
        var previous = Settings.GetString(LastVersionKey);
        Settings.Set(LastVersionKey, AppPaths.Version);
        if (!Enabled) return;
        try
        {
            if (File.Exists(PendingFile)) Log.MergeJson(File.ReadAllText(PendingFile));
        }
        catch { }
        Log.Launched();
        if (previous.Length > 0 && previous != AppPaths.Version) Log.Updated(previous, AppPaths.Version, true);
        Save();
        sendTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(1) };
        sendTimer.Tick += (_, _) => Send();
        sendTimer.Start();
        // A first send soon after launch, so a short session still reports.
        _ = Task.Delay(TimeSpan.FromMinutes(2)).ContinueWith(_ => Send(), TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>At quit: a workout never pushed or trashed counts as unpushed, and what's left is kept for the next launch.</summary>
    public static void Quitting()
    {
        if (!Enabled) return;
        Log.WorkoutOutcome(UsageOutcome.Unpushed);
        Save();
    }

    public static void PanelOpen(UsagePanel panel, double seconds)
    {
        if (Enabled) Log.PanelOpen(panel, seconds);
    }

    // What the running workout uses is tracked in the core whether or not usage data is
    // on; only what's recorded is gated.
    public static void WorkoutStarted() => Log.WorkoutStarted();
    public static void Overlay(bool on) => Log.Overlay(on);
    public static void ErgWritten() => Log.ErgWritten();
    public static void GearingWritten() => Log.GearingWritten();

    public static void WorkoutEnded(WorkoutMode mode, bool plan, bool stepChime, double seconds)
    {
        if (Enabled) Log.WorkoutEnded(mode, plan, stepChime, seconds);
    }

    public static void WorkoutOutcome(UsageOutcome outcome)
    {
        if (Enabled) Log.WorkoutOutcome(outcome);
    }

    public static void PushResult(bool ok, string code, double? seconds)
    {
        if (Enabled) Log.PushResult(ok, code, seconds);
    }

    public static void UpdateFailed(string to)
    {
        if (Enabled) Log.Updated(AppPaths.Version, to, false);
    }

    /// <summary>A warning or error in the session log: its target and level only.</summary>
    public static void Problem(string target, bool error)
    {
        if (Enabled && target != "usage") Log.Problem(target, error);
    }

    public static void LandscapeMinute(uint frames, uint over20, uint over33)
    {
        if (Enabled && frames > 0) Log.LandscapeMinute(frames, over20, over33);
    }

    public static void Onboarding(string furthest, bool finished)
    {
        if (Enabled) Log.Onboarding(furthest, finished);
    }

    private static UsageContext? Context()
    {
        var id = Settings.GetString(InstallIdKey);
        if (id.Length == 0) return null;
        var cpu = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x86_64";
        return new UsageContext(id, AppPaths.Version, AppPaths.OsVersion, cpu);
    }

    private static void Save()
    {
        try
        {
            if (Context() is not UsageContext context || Log.PendingJson(context) is not string json)
            {
                File.Delete(PendingFile);
                return;
            }
            Directory.CreateDirectory(AppPaths.Config);
            File.WriteAllText(PendingFile, json);
        }
        catch { }
    }

    public static async void Send()
    {
        if (!Enabled || Context() is not UsageContext context || Log.PendingJson(context) is not string json || Account is not AccountStore account) return;
        Save();
        try
        {
            await account.SendUsage(json);
            Log.Clear();
            Save();
        }
        catch (Exception error)
        {
            // Kept on disk; the next hour tries again.
            SessionLog.Shared.Info("usage", $"Usage data not sent: {error.Message}");
        }
    }
}
