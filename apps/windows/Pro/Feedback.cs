using System;
using System.IO;

namespace Trainpane;

/// <summary>
/// "Send feedback": a copy of this session's log on the Desktop, shown in Explorer, and a
/// new email to feedback@trainpane.com with the app version, Windows version and connected
/// devices filled in, asking for the log to be attached. A mailto link cannot carry an
/// attachment, and nothing is sent until the tester presses Send in their own email app.
/// </summary>
static class Feedback
{
    public const string Address = "feedback@trainpane.com";

    public static void Compose(string[] devices)
    {
        var log = SessionLog.Shared;
        var subject = "TrainPane feedback";
        var body = $"What happened, or what would you like to see?\n\n\n\n——\nTrainPane {AppPaths.Version} · {AppPaths.OsVersion}\n" +
                   $"Connected: {(devices.Length == 0 ? "nothing" : string.Join(", ", devices))}";
        // A copy, named for the person reading the email, so the live file keeps going.
        var copy = Path.Combine(AppPaths.Desktop, $"TrainPane log {DateTime.Now:yyyy-MM-dd HHmmss}.log");
        try
        {
            log.Export(copy);
            Shell.Reveal(copy);
            body += $"\n\nPlease attach \"{Path.GetFileName(copy)}\" from your Desktop.";
        }
        catch (Exception error)
        {
            log.Error("feedback", $"Saving the log to the Desktop failed: {error.Message}");
        }
        Shell.Open($"mailto:{Address}?subject={Uri.EscapeDataString(subject)}&body={Uri.EscapeDataString(body)}");
        log.Info("feedback", "Opened a feedback email; the log is on the Desktop");
    }
}
