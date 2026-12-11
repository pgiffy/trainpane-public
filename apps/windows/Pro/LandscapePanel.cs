using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using uniffi.trainpane;

namespace Trainpane;

/// <summary>
/// Endless ink-wash hills that scroll by distance travelled, with a runner or rider standing
/// in front. Drives the vendored shan-shui-inf page (vendor/shan-shui-inf), unmodified;
/// landscape-bridge.js, shared with the macOS app, is run once it loads and exposes
/// <c>trainpaneLandscape.update(...)</c>, which this calls twice a second. Display only — see
/// core/src/landscape.rs for how a ride, which has no distance of its own, moves the scene.
/// </summary>
sealed class LandscapePanel : IExtraPanel
{
    private const string Host = "landscape.trainpane";
    private static readonly Size Size = new(520, 200);
    private static string Folder => Path.Combine(AppPaths.Local, "landscape");

    private readonly SensorStore sensors;
    private readonly Func<bool> km;
    private readonly GeometryStore geometry;
    private readonly PanelConfig config = new("Landscape", "⛰", Theme.Amber) { BaseSize = Size, Closable = true };
    private readonly Border placeholder = new() { Width = Size.Width, Height = Size.Height, Background = Theme.Brush(Theme.Void) };
    private readonly TextBlock note = Theme.Text("", 9, Theme.InkFaint);
    private readonly HostedWebView web;
    private readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromSeconds(0.5) };
    /// <summary>A minute of frame times for usage data (kept only if the athlete opted in).</summary>
    private readonly DispatcherTimer frameMinute = new() { Interval = TimeSpan.FromMinutes(1) };
    /// <summary>Travel outside a workout, the panel's own. During a workout the scene follows the workout's count.</summary>
    private readonly LandscapeTravel travel = new();
    /// <summary>Where the panel's own travel starts counting from: the workout's distance once a workout ends.</summary>
    private double travelOffset;
    private double? workoutMeters;
    /// <summary>The scene on screen or loading, so a second request for the same one does not regenerate the hills.</summary>
    private string? currentSeed;
    private DateTimeOffset? lastWorkoutStart;
    private string bridge = "";
    /// <summary>False until the page and the bridge are in place, so no update goes into a page that cannot take it.</summary>
    private bool ready;
    private bool reportedBridgeError;
    private bool failed;

    public LandscapePanel(SensorStore sensors, Func<bool> km, GeometryStore geometry, Action onClose)
    {
        this.sensors = sensors;
        this.km = km;
        this.geometry = geometry;
        note.HorizontalAlignment = HorizontalAlignment.Center;
        note.VerticalAlignment = VerticalAlignment.Center;
        placeholder.Child = note;
        web = new HostedWebView(placeholder);
        Panel = new MovablePanel(config, () => geometry.Geometry, value => geometry.Geometry = value, placeholder, onClose);
        tick.Tick += (_, _) => Update();
        frameMinute.Tick += (_, _) => ReportFrames();
        frameMinute.Start();
        Start();
    }

    public MovablePanel Panel { get; }

    private async void Start()
    {
        try
        {
            bridge = Unpack();
            var core = await web.Ready();
            core.SetVirtualHostNameToFolderMapping(Host, Folder, CoreWebView2HostResourceAccessKind.Deny);
            core.NavigationCompleted += async (_, args) =>
            {
                if (!args.IsSuccess)
                {
                    SessionLog.Shared.Warn("landscape", $"Scene failed to load: {args.WebErrorStatus}");
                    return;
                }
                try
                {
                    await core.ExecuteScriptAsync(bridge);
                    ready = true;
                    reportedBridgeError = false;
                    SessionLog.Shared.Info("landscape", "Scene loaded");
                    Update();
                }
                catch (Exception error)
                {
                    SessionLog.Shared.Error("landscape", $"Bridge failed: {error.Message}");
                }
            };
            Restart(Seed());
            tick.Start();
        }
        catch (Exception error)
        {
            failed = true;
            note.Text = WebViews.RuntimeVersion == null ? "NEEDS THE MICROSOFT EDGE WEBVIEW2 RUNTIME" : error.Message.ToUpperInvariant();
            SessionLog.Shared.Error("landscape", $"Landscape unavailable: {error.Message}");
            web.Wanted = false;
        }
    }

    /// <summary>Writes the page and the bridge out of the exe, where the web view can read them. Returns the bridge.</summary>
    private static string Unpack()
    {
        Directory.CreateDirectory(Folder);
        var assembly = Assembly.GetExecutingAssembly();
        string bridgeSource = "";
        foreach (var name in new[] { "index.html", "LICENSE", "landscape-bridge.js" })
        {
            using var stream = assembly.GetManifestResourceStream("landscape/" + name)
                ?? throw new InvalidOperationException($"landscape/{name} missing from the app");
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            var bytes = memory.ToArray();
            File.WriteAllBytes(Path.Combine(Folder, name), bytes);
            if (name == "landscape-bridge.js") bridgeSource = System.Text.Encoding.UTF8.GetString(bytes);
        }
        return bridgeSource;
    }

    /// <summary>
    /// The page seeds its generator from a string; the clock gives each scene new hills.
    /// During a workout its start is the seed, so reopening mid-workout shows the same hills.
    /// </summary>
    private string Seed() => (sensors.Snapshot.WorkoutStartedAt ?? DateTimeOffset.Now).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    /// <summary>A fresh scene: new hills from <paramref name="seed"/>, and travel back to zero.</summary>
    private void Restart(string seed)
    {
        if (seed == currentSeed || web.View.CoreWebView2 is not CoreWebView2 core) return;
        currentSeed = seed;
        ready = false;
        travel.Reset();
        travelOffset = 0;
        workoutMeters = null;
        // The page reads its seed from the query string, the same as on the web.
        core.Navigate($"https://{Host}/index.html?seed={Uri.EscapeDataString(seed)}");
        SessionLog.Shared.Info("landscape", $"New scene, seed {seed}");
    }

    /// <summary>Whatever the sensors report moves the scene: a treadmill's speed, otherwise a trainer's power.</summary>
    private void Update()
    {
        var s = sensors.Snapshot;
        if (s.WorkoutStartedAt != lastWorkoutStart)
        {
            lastWorkoutStart = s.WorkoutStartedAt;
            if (s.WorkoutStartedAt != null) Restart(Seed());
        }
        if (s.WorkoutActive)
        {
            workoutMeters = s.WorkoutLandscapeMeters;
            Send(s.WorkoutLandscapeMeters, Mode(s));
            return;
        }
        if (workoutMeters is double finished)
        {
            // The workout just ended: carry on from where it left off.
            workoutMeters = null;
            travel.Reset();
            travelOffset = finished;
        }
        var reading = travel.Update(new TravelInput(
            Now: SensorStore.Now,
            DistanceMeters: s.HasDistance ? s.DistanceMeters : null,
            SpeedMps: s.HasPace ? s.SpeedMps : null,
            PowerWatts: s.HasPower ? s.PowerWatts : null));
        Send(travelOffset + reading.Meters, Mode(s));
    }

    /// <summary>The figure: the workout's sport, or outside a workout whatever is moving the scene.</summary>
    private static string Mode(SensorSnapshot s) => s.WorkoutMode switch
    {
        WorkoutMode.Running => "run",
        WorkoutMode.Biking => "ride",
        _ => !s.WorkoutActive && s.HasDistance ? "run" : !s.WorkoutActive && s.HasPower ? "ride" : "none",
    };

    private async void ReportFrames()
    {
        if (!ready || !Usage.Enabled || web.View.CoreWebView2 is not CoreWebView2 core) return;
        try
        {
            // ExecuteScriptAsync answers in JSON: a quoted "frames,over20,over33".
            var parts = (await core.ExecuteScriptAsync("trainpaneLandscape.takeFrameStats()")).Trim('"').Split(',');
            if (parts.Length == 3 && uint.TryParse(parts[0], out var frames) && uint.TryParse(parts[1], out var over20) && uint.TryParse(parts[2], out var over33))
            {
                Usage.LandscapeMinute(frames, over20, over33);
            }
        }
        catch
        {
            // Usage data is best effort; the scene carries on.
        }
    }

    private async void Send(double meters, string mode)
    {
        if (!ready || web.View.CoreWebView2 is not CoreWebView2 core) return;
        var useKm = km();
        var script = string.Format(CultureInfo.InvariantCulture, "trainpaneLandscape.update({0}, '{1}', {2}, '{3}')",
            meters, mode, useKm ? 1000.0 : 1609.344, useKm ? "km" : "mi");
        try
        {
            await core.ExecuteScriptAsync(script);
        }
        catch (Exception error)
        {
            if (reportedBridgeError) return;
            reportedBridgeError = true;
            SessionLog.Shared.Error("landscape", $"Bridge call failed: {error.Message}");
        }
    }

    public void Refresh(bool customizing)
    {
        Panel.Update(config, customizing);
        if (failed) return;
        web.Wanted = !customizing;
        note.Text = customizing ? "◎ CUSTOMIZING" : "";
    }

    public void Close()
    {
        tick.Stop();
        frameMinute.Stop();
        web.Close();
    }
}
