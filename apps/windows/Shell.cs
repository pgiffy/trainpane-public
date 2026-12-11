using System;
using System.Diagnostics;

namespace Trainpane;

/// <summary>Hands URLs, mail links and files to Windows.</summary>
static class Shell
{
    public static void Open(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            SessionLog.Shared.Warn("app", $"Cannot open {target}: {error.Message}");
        }
    }

    /// <summary>Opens Explorer with <paramref name="path"/> selected.</summary>
    public static void Reveal(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception error)
        {
            SessionLog.Shared.Warn("app", $"Cannot show {path}: {error.Message}");
        }
    }
}
