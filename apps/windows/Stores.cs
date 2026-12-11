using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Trainpane;

enum PanelId { Pace, Mileage, Incline, Power, Cadence, HeartRate, Workout, Engine, Plan, Erg, Ftp }

static class PanelIds
{
    public static readonly PanelId[] All = Enum.GetValues<PanelId>();

    /// <summary>The macOS app's raw values, so a layout reads the same on both.</summary>
    public static string Key(this PanelId id) => id switch
    {
        PanelId.HeartRate => "heartRate",
        _ => id.ToString().ToLowerInvariant(),
    };
}

/// <summary>A movable panel's place: normalised centre, scale on each axis, and whether it is minimised.</summary>
sealed record PanelState(
    [property: JsonPropertyName("x")] double X,
    [property: JsonPropertyName("y")] double Y,
    [property: JsonPropertyName("scaleX")] double ScaleX = 1,
    [property: JsonPropertyName("scaleY")] double ScaleY = 1,
    [property: JsonPropertyName("minimized")] bool Minimized = false,
    // Where its minimized chip sits on the canvas (normalised centre), once dragged out of
    // the minimized bar; null keeps it in the bar.
    [property: JsonPropertyName("chipX"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ChipX = null,
    [property: JsonPropertyName("chipY"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ChipY = null)
{
    /// <summary>Minimized in place: the chip takes the panel's spot on the canvas rather than the bar.</summary>
    public PanelState MinimizedInPlace() => this with { Minimized = true, ChipX = X, ChipY = Y };

    /// <summary>Restored where its chip sits, so the panel grows back in place.</summary>
    public PanelState Restored() => this with
    {
        Minimized = false,
        X = ChipX is double cx ? Clamp01(cx) : X,
        Y = ChipY is double cy ? Clamp01(cy) : Y,
        ChipX = null,
        ChipY = null,
    };

    public static double ClampScale(double value) => Math.Clamp(value, 0.5, 3.0);
    public static double Clamp01(double value) => Math.Clamp(value, 0.05, 0.95);
}

/// <summary>Where every telemetry panel sits, persisted on every change.</summary>
sealed class LayoutStore
{
    private const string Key = "panelLayout.v1";
    /// <summary>Same key and format as the macOS app: the removed panels' raw values.</summary>
    private const string RemovedKey = "panelRemoved.v1";

    public static readonly Dictionary<PanelId, PanelState> Defaults = new()
    {
        [PanelId.Pace] = new(0.28, 0.22),
        [PanelId.Mileage] = new(0.72, 0.55),
        [PanelId.Incline] = new(0.72, 0.22),
        [PanelId.Power] = new(0.28, 0.72),
        [PanelId.Cadence] = new(0.72, 0.72),
        [PanelId.HeartRate] = new(0.5, 0.85),
        [PanelId.Workout] = new(0.5, 0.4),
        [PanelId.Engine] = new(0.28, 0.47),
        [PanelId.Plan] = new(0.5, 0.62),
        [PanelId.Erg] = new(0.9, 0.4),
        [PanelId.Ftp] = new(0.9, 0.22),
    };

    private readonly Dictionary<PanelId, PanelState> panels;
    /// <summary>
    /// Panels taken off the canvas and out of the minimized bar entirely. Their
    /// <see cref="PanelState"/> is kept, so bringing one back puts it where it was.
    /// </summary>
    private readonly HashSet<PanelId> removed = new();
    public bool Customizing;

    public LayoutStore()
    {
        panels = new Dictionary<PanelId, PanelState>(Defaults);
        var storedRemoved = Settings.Get<string[]>(RemovedKey) ?? Array.Empty<string>();
        foreach (var id in PanelIds.All) if (storedRemoved.Contains(id.Key())) removed.Add(id);
        var stored = Settings.Get<Dictionary<string, PanelState>>(Key);
        if (stored == null) return;
        foreach (var id in PanelIds.All)
        {
            if (stored.TryGetValue(id.Key(), out var state) && state != null) panels[id] = state;
        }
    }

    public PanelState this[PanelId id]
    {
        get => panels.TryGetValue(id, out var state) ? state : new PanelState(0.5, 0.5);
        set
        {
            panels[id] = value;
            Save();
        }
    }

    /// <summary>Removed panels, in panel order.</summary>
    public PanelId[] Removed => PanelIds.All.Where(removed.Contains).ToArray();

    public bool IsRemoved(PanelId id) => removed.Contains(id);

    public void Remove(PanelId id)
    {
        if (removed.Add(id)) SaveRemoved();
    }

    public void Restore(PanelId id)
    {
        if (removed.Remove(id)) SaveRemoved();
    }

    public void RestoreAll()
    {
        removed.Clear();
        SaveRemoved();
    }

    /// <summary>Back to the default layout, with every removed panel returned.</summary>
    public void Reset()
    {
        foreach (var (id, state) in Defaults) panels[id] = state;
        Save();
        RestoreAll();
    }

    private void SaveRemoved() => Settings.Set(RemovedKey, Removed.Select(id => id.Key()).OrderBy(key => key, StringComparer.Ordinal).ToArray());

    private void Save() => Settings.Set(Key, panels.ToDictionary(pair => pair.Key.Key(), pair => pair.Value));
}
