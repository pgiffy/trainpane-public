using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace Trainpane;

/// <summary>
/// Crash reports. Windows keeps no per-app crash reports an app can read, so an unhandled
/// exception writes its own to %LOCALAPPDATA%\TrainPane\Crashes before the process ends.
/// On the next launch this finds any written since the last check and asks whether to send
/// the newest, with the crashed session's log, to the TrainPane API
/// (backend/src/routes/crashReports.js). Nothing is sent without a yes.
/// </summary>
static class CrashReporter
{
    private const string CheckedKey = "crashReportsCheckedAt";
    /// <summary>The API takes up to 2 MB a report; these keep well inside it.</summary>
    private const int MaxReportBytes = 900_000;
    private const int MaxLogBytes = 600_000;

    /// <summary>Writes a report for an exception that is about to end the process.</summary>
    public static void Record(Exception error, string source)
    {
        try
        {
            SessionLog.Shared.Error("crash", $"{source}: {error}");
            Directory.CreateDirectory(AppPaths.Crashes);
            var report = new StringBuilder()
                .AppendLine($"TrainPane {AppPaths.Version} on {AppPaths.OsVersion} ({(Environment.Is64BitProcess ? "x64" : "x86")})")
                .AppendLine($"Time: {DateTimeOffset.Now:O}")
                .AppendLine($"Source: {source}")
                .AppendLine($"Session log: {Path.GetFileName(SessionLog.Shared.FilePath)}")
                .AppendLine()
                .AppendLine(error.ToString())
                .ToString();
            File.WriteAllText(Path.Combine(AppPaths.Crashes, $"Trainpane-{DateTime.Now:yyyy-MM-dd-HHmmss}.crash.txt"), report);
        }
        catch
        {
            // Already going down; nothing more to do.
        }
    }

    /// <summary>Looks for crash reports from earlier launches and offers to send the newest.</summary>
    public static async void CheckAtLaunch(Window owner, AccountStore account)
    {
        var lastChecked = Settings.Get<DateTime?>(CheckedKey);
        Settings.Set(CheckedKey, DateTime.UtcNow);
        // The first launch with this feature starts the clock; older crashes aren't offered.
        if (lastChecked is not DateTime since || NewestReport(since) is not string report) return;
        SessionLog.Shared.Warn("crash", $"Found a crash report from the last session: {Path.GetFileName(report)}");
        var choice = Dialogs.Ask(owner, "TrainPane quit unexpectedly last time",
            "Send the crash report and that session's log to help fix it? They include your Windows version, the devices you connected and what the app was doing. See trainpane.com/privacy.",
            new[] { "Send Report", "Don't Send" }, out var note, new[] { Theme.Lime }, "What were you doing? (optional)");
        if (choice != 0)
        {
            SessionLog.Shared.Info("crash", "Crash report not sent");
            return;
        }
        try
        {
            await account.SendCrashReport(Payload(report, note));
            SessionLog.Shared.Info("crash", "Crash report sent");
        }
        catch (Exception error)
        {
            SessionLog.Shared.Error("crash", $"Sending the crash report failed: {error.Message}");
        }
    }

    private static string? NewestReport(DateTime since)
    {
        if (!Directory.Exists(AppPaths.Crashes)) return null;
        return new DirectoryInfo(AppPaths.Crashes).GetFiles("Trainpane-*.crash.txt")
            .Where(file => file.LastWriteTimeUtc > since)
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .FirstOrDefault()?.FullName;
    }

    private static string Payload(string report, string note)
    {
        var fields = new System.Collections.Generic.Dictionary<string, string>
        {
            ["app_version"] = AppPaths.Version,
            ["build"] = AppPaths.Version,
            // The API's field for the OS version is named for the first app.
            ["macos"] = AppPaths.OsVersion,
            ["report_name"] = Path.GetFileName(report),
            ["report"] = Tail(report, MaxReportBytes) ?? "",
            ["note"] = note.Length > 1000 ? note[..1000] : note,
        };
        // The session that crashed: its last lines matter most, so keep the end.
        if (SessionLog.PreviousSession() is string log) fields["log"] = Tail(log, MaxLogBytes) ?? "";
        return JsonSerializer.Serialize(fields);
    }

    /// <summary>The last <paramref name="bytes"/> of a text file, decoded leniently.</summary>
    private static string? Tail(string path, int bytes)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var start = Math.Max(0, stream.Length - bytes);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch
        {
            return null;
        }
    }
}
