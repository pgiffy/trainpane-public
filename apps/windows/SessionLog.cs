using System;
using System.IO;
using System.Linq;
using System.Text;
using uniffi.trainpane;

namespace Trainpane;

/// <summary>
/// One log file per launch in %LOCALAPPDATA%\TrainPane\Logs. Each line is written as it
/// happens, so a crash or a hung BLE stack still leaves everything up to that point on
/// disk. The Rust core logs into the same file through <see cref="LogSink"/>, so its decode
/// failures, plan loads and ERG decisions sit in order with the app's connection events.
/// </summary>
sealed class SessionLog : LogSink
{
    public static readonly SessionLog Shared = new();

    /// <summary>Older sessions are pruned at launch beyond this many files.</summary>
    private const int Keep = 20;

    public readonly string FilePath;
    /// <summary>The writer is not thread-safe, and the core may call in from any thread.</summary>
    private readonly object gate = new();
    private StreamWriter? writer;

    private SessionLog()
    {
        FilePath = Path.Combine(AppPaths.Logs, $"session-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.log");
    }

    /// <summary>
    /// Opens this session's file and routes core logging into it. Logging never stops the
    /// app: if the file cannot be created, lines are simply dropped.
    /// </summary>
    public void Start()
    {
        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.Logs);
                var stream = new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
                PruneOldSessions();
            }
            catch
            {
                writer = null;
            }
        }
        Info("app", $"TrainPane {AppPaths.Version} on {AppPaths.OsVersion}");
        try
        {
            TrainpaneMethods.SetLogSink(this, LogLevel.Info);
        }
        catch (Exception error)
        {
            // The core missing or mismatched is reported by the window; the log still works.
            Error("app", $"Cannot reach the core: {error.Message}");
        }
    }

    public void Info(string target, string message) => Write(LogLevel.Info, target, message);
    public void Warn(string target, string message) => Write(LogLevel.Warn, target, message);
    public void Error(string target, string message) => Write(LogLevel.Error, target, message);

    public void Write(LogLevel level, string target, string message)
    {
#if PRO
        // Usage data counts warnings and errors by target, never the message.
        if (level is LogLevel.Warn or LogLevel.Error) Usage.Problem(target, level == LogLevel.Error);
#endif
        var line = $"{DateTimeOffset.Now:yyyy-MM-ddTHH:mm:ss.fffzzz} {Label(level)} [{target}] {message}";
        lock (gate)
        {
            try { writer?.WriteLine(line); } catch { }
        }
    }

    /// <summary><see cref="LogSink"/>: everything the Rust core logs arrives here.</summary>
    public void Log(LogLevel level, string target, string message) => Write(level, target, message);

    /// <summary>Copies this session's log to <paramref name="destination"/>, replacing anything already there.</summary>
    public void Export(string destination)
    {
        lock (gate)
        {
            writer?.Flush();
            using var source = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var target = new FileStream(destination, FileMode.Create, FileAccess.Write);
            source.CopyTo(target);
        }
    }

    private static string Label(LogLevel level) => level switch
    {
        LogLevel.Error => "ERROR",
        LogLevel.Warn => "WARN ",
        LogLevel.Info => "INFO ",
        LogLevel.Debug => "DEBUG",
        _ => "TRACE",
    };

    private static string[] Sessions() =>
        Directory.Exists(AppPaths.Logs)
            ? Directory.GetFiles(AppPaths.Logs, "session-*.log").OrderBy(Path.GetFileName, StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();

    /// <summary>The log of the launch before this one, e.g. the session that just crashed.</summary>
    public static string? PreviousSession()
    {
        var current = Path.GetFileName(Shared.FilePath);
        return Sessions().LastOrDefault(path => string.CompareOrdinal(Path.GetFileName(path), current) < 0);
    }

    /// <summary>Session names sort by time, so the oldest are first.</summary>
    private static void PruneOldSessions()
    {
        var sessions = Sessions();
        foreach (var old in sessions.Take(Math.Max(0, sessions.Length - Keep)))
        {
            try { File.Delete(old); } catch { }
        }
    }
}
