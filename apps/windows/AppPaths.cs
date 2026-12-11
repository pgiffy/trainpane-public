using System;
using System.IO;
using System.Reflection;

namespace Trainpane;

/// <summary>
/// Locations on disk that carry the product name, kept in one place. The macOS app keeps
/// config in ~/.config/trainpane; on Windows it lives where Windows apps keep theirs.
/// </summary>
static class AppPaths
{
    /// <summary>Plans (<c>workouts\</c>), <c>push.json</c>, <c>account.json</c> and the settings, in the roaming profile.</summary>
    public static string Config => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Trainpane");

    /// <summary>Machine-local: session logs, crash reports, the WebView2 profile, the unpacked Landscape page.</summary>
    public static string Local => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Trainpane");

    public static string Logs => Path.Combine(Local, "Logs");
    public static string Crashes => Path.Combine(Local, "Crashes");
    public static string WebView => Path.Combine(Local, "WebView2");

    public static string Desktop => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    public static string Downloads
    {
        get
        {
            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            return Directory.Exists(downloads) ? downloads : Desktop;
        }
    }

    /// <summary>The release version, stamped from the tag by the release workflow; "0.0.0" in a local build.</summary>
    public static string Version
    {
        get
        {
            var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
            var plus = version.IndexOf('+');
            return plus < 0 ? version : version[..plus];
        }
    }

    public static string OsVersion => $"Windows {Environment.OSVersion.Version}";
}
