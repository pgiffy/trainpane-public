using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Trainpane;

/// <summary>
/// Optional panels that have nothing to do with a connected sensor, toggled from Extras.
/// New non-telemetry panels join this enum, not <see cref="PanelId"/>.
/// </summary>
enum ExtraPanelId { Whiteboard, Countdown, WebPage, Stopwatch, Landscape, Territory }

static class ExtraPanels
{
    public static readonly ExtraPanelId[] All = Enum.GetValues<ExtraPanelId>();

    /// <summary>
    /// The panels Extras lists. Territory is held back for now: its code stays, but it can't
    /// be opened, and one left open by an older build is closed at launch.
    /// </summary>
    public static readonly ExtraPanelId[] Offered = All.Where(id => id != ExtraPanelId.Territory).ToArray();

    public static string Key(this ExtraPanelId id) => id switch
    {
        ExtraPanelId.WebPage => "webPage",
        _ => id.ToString().ToLowerInvariant(),
    };

    public static string Title(this ExtraPanelId id) => id switch
    {
        ExtraPanelId.Whiteboard => "Whiteboard",
        ExtraPanelId.Countdown => "Countdown",
        ExtraPanelId.WebPage => "Web Page",
        ExtraPanelId.Stopwatch => "Stopwatch",
        ExtraPanelId.Landscape => "Landscape",
        _ => "Territory",
    };

    public static string Glyph(this ExtraPanelId id) => id switch
    {
        ExtraPanelId.Whiteboard => "✎",
        ExtraPanelId.Countdown => "⚑",
        ExtraPanelId.WebPage => "⊞",
        ExtraPanelId.Stopwatch => "◷",
        ExtraPanelId.Landscape => "⛰",
        _ => "◩",
    };
}

/// <summary>Which optional panels are shown: an on/off switch that persists across launches.</summary>
sealed class ExtrasStore
{
    private const string Key = "extraPanels.v1";
    private readonly HashSet<ExtraPanelId> visible;

    public ExtrasStore()
    {
        var stored = Settings.Get<string[]>(Key) ?? Array.Empty<string>();
        visible = ExtraPanels.Offered.Where(id => stored.Contains(id.Key())).ToHashSet();
    }

    public bool Contains(ExtraPanelId id) => visible.Contains(id);
    public bool Any => visible.Count > 0;

    public void Toggle(ExtraPanelId id)
    {
        if (!visible.Remove(id)) visible.Add(id);
        Settings.Set(Key, visible.Select(item => item.Key()).ToArray());
    }
}

/// <summary>A persisted box position for one of the extra panels.</summary>
sealed class GeometryStore
{
    private readonly string key;
    private PanelState geometry;

    public GeometryStore(string key, PanelState fallback)
    {
        this.key = key;
        geometry = Settings.Get<PanelState>(key) ?? fallback;
    }

    public PanelState Geometry
    {
        get => geometry;
        set
        {
            geometry = value;
            Settings.Set(key, value);
        }
    }
}

/// <summary>Race name and target date for the Countdown panel.</summary>
sealed class RaceCountdownStore
{
    private const string Key = "raceCountdown.v1";

    private sealed record Record(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("date")] DateTime Date);

    public string Name { get; private set; } = "";
    public DateTime? Date { get; private set; }
    public readonly GeometryStore Geometry = new("raceCountdown.geometry.v1", new PanelState(0.82, 0.32));

    public RaceCountdownStore()
    {
        if (Settings.Get<Record>(Key) is Record record)
        {
            Name = record.Name;
            Date = record.Date;
        }
    }

    public void Set(string name, DateTime date)
    {
        Name = name;
        Date = date.Date;
        Settings.Set(Key, new Record(name, date.Date));
    }

    public void Clear()
    {
        Name = "";
        Date = null;
        Settings.Remove(Key);
    }
}

/// <summary>The last URL loaded in the Web Page panel.</summary>
sealed class WebPageStore
{
    private const string Key = "webPage.v1";
    public readonly GeometryStore Geometry = new("webPage.geometry.v1", new PanelState(0.5, 0.5));

    public string Url
    {
        get => Settings.GetString(Key);
        set => Settings.Set(Key, value);
    }
}
