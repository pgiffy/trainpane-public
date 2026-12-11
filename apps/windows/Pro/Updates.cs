using System;
using System.Threading.Tasks;
using Velopack;

namespace Trainpane;

/// <summary>
/// Updates for an installed app (Velopack, from TrainPane-Setup.exe). At launch it checks
/// trainpane.com for a newer release and downloads it in the background; the update is
/// applied once the app quits, so it never interrupts a workout, and the next launch is the
/// new version. A copy that wasn't installed (a build, or the self-test) skips all of it.
/// </summary>
static class Updates
{
    public const string FeedUrl = "https://trainpane.com/downloads/windows";

    private static UpdateManager? manager;
    private static VelopackAsset? ready;

    public static async void CheckInBackground()
    {
        string? found = null;
        try
        {
            var mgr = new UpdateManager(FeedUrl);
            if (!mgr.IsInstalled) return;
            manager = mgr;
            var update = await mgr.CheckForUpdatesAsync();
            if (update == null) return;
            found = update.TargetFullRelease.Version.ToString();
            SessionLog.Shared.Info("update", $"Downloading TrainPane {update.TargetFullRelease.Version}");
            await mgr.DownloadUpdatesAsync(update);
            ready = update.TargetFullRelease;
            SessionLog.Shared.Info("update", $"TrainPane {ready.Version} installs when you quit");
        }
        catch (Exception error)
        {
            SessionLog.Shared.Warn("update", $"Update check failed: {error.Message}");
            // Only a found update that couldn't download counts; being offline isn't a failed update.
            if (found != null) Usage.UpdateFailed(found);
        }
    }

    /// <summary>Hands a downloaded update to the updater, which applies it once this process has exited.</summary>
    public static void ApplyOnExit()
    {
        if (manager == null || ready == null) return;
        try
        {
            manager.WaitExitThenApplyUpdates(ready, silent: true, restart: false);
        }
        catch (Exception error)
        {
            SessionLog.Shared.Warn("update", $"Couldn't apply the update: {error.Message}");
            Usage.UpdateFailed(ready.Version.ToString());
        }
    }
}
