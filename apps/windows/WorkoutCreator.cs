using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Rectangle = System.Windows.Shapes.Rectangle;
using uniffi.trainpane;

namespace Trainpane;

/// <summary>
/// A plan being edited. Fields stay as the athlete typed them, so a half-typed value never
/// gets reformatted under the cursor; <see cref="Json"/> turns them into the plan format
/// (docs/workout-plans.md) and the core validates the result.
/// </summary>
sealed class DraftPlan
{
    public string Name = "New workout";
    public PlanSport Sport = PlanSport.Bike;
    /// <summary>"hideClock": the workout runs without its time and distance left showing.</summary>
    public bool HideClock;
    public List<DraftEntry> Entries = Starting(PlanSport.Bike);

    /// <summary>The steps a new plan starts with. A run starts straight into its main effort, with no warmup.</summary>
    public static List<DraftEntry> Starting(PlanSport sport) => sport == PlanSport.Bike
        ? new()
        {
            new DraftEntry(new DraftStep { Name = "Warmup", Duration = "10:00", Watts = "120", ToWatts = "180", Ramp = true }),
            new DraftEntry(new DraftStep { Name = "Main", Duration = "20:00", Watts = "200" }),
            new DraftEntry(new DraftStep { Name = "Cooldown", Duration = "5:00", Watts = "110" }),
        }
        : new()
        {
            new DraftEntry(new DraftStep { Name = "Main", Duration = "25:00", Pace = "9:30" }),
            new DraftEntry(new DraftStep { Name = "Cooldown", Duration = "5:00", Pace = "11:30" }),
        };

    /// <summary>
    /// Switches sport. Steps still as a new plan starts them become the other sport's starting
    /// steps; edited steps stay, and a ramp with no end in the new sport's unit gets its start
    /// as its end, so the plan stays valid and the chart keeps showing it.
    /// </summary>
    public void SwitchSport(PlanSport next)
    {
        if (next == Sport) return;
        if (Content(Entries) == Content(Starting(Sport)))
        {
            Entries = Starting(next);
        }
        else
        {
            foreach (var step in Entries.SelectMany(e => e.Steps).Where(s => s.Ramp))
            {
                if (next == PlanSport.Run && step.ToPace.Trim().Length == 0) step.ToPace = step.Pace;
                if (next == PlanSport.Bike && step.ToWatts.Trim().Length == 0) step.ToWatts = step.Watts;
            }
            // A ride is always timed, so a run step in miles becomes its time at its pace.
            if (next == PlanSport.Bike)
            {
                foreach (var step in Entries.SelectMany(e => e.Steps).Where(s => s.Miles)) step.ToggleMiles();
            }
        }
        Sport = next;
    }

    private static string Content(List<DraftEntry> entries) => string.Join("|", entries.Select(e =>
        (e.IsBlock ? e.RepeatCount : "-") + ":" + string.Join(";", e.Steps.Select(s =>
            $"{s.Name},{s.Duration},{s.Watts},{s.ToWatts},{s.Pace},{s.ToPace},{s.Ramp},{s.Erg},{s.Miles}"))));

    /// <summary>The plan file, or the first problem the core would not give a useful message for.</summary>
    public string Json()
    {
        var lines = new List<string>
        {
            "{", "  \"version\": 1,", $"  \"name\": {Quoted(Name.Trim())},",
            $"  \"sport\": \"{(Sport == PlanSport.Bike ? "bike" : "run")}\",",
        };
        if (HideClock) lines.Add("  \"hideClock\": true,");
        lines.Add("  \"steps\": [");
        var ordinal = 0;
        for (var index = 0; index < Entries.Count; index++)
        {
            var entry = Entries[index];
            var comma = index == Entries.Count - 1 ? "" : ",";
            if (entry.IsBlock)
            {
                if (!int.TryParse(entry.RepeatCount.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count <= 0)
                {
                    throw new PlanException.Invalid($"Step {ordinal + 1}: repeat count must be a whole number above 0");
                }
                lines.Add($"    {{ \"repeat\": {count}, \"steps\": [");
                for (var inner = 0; inner < entry.Steps.Count; inner++)
                {
                    ordinal++;
                    lines.Add("      " + StepJson(entry.Steps[inner], ordinal) + (inner == entry.Steps.Count - 1 ? "" : ","));
                }
                lines.Add("    ]}" + comma);
            }
            else if (entry.Steps.Count > 0)
            {
                ordinal++;
                lines.Add("    " + StepJson(entry.Steps[0], ordinal) + comma);
            }
        }
        lines.AddRange(new[] { "  ]", "}", "" });
        return string.Join("\n", lines);
    }

    private string StepJson(DraftStep step, int ordinal)
    {
        // A run step is as long as a time or a distance; a ride is always timed. "1.5 mi"
        // and "400 m" read as distances whichever way the step is set.
        string length;
        if (Miles.ParseUntil(step.Duration) is double until)
        {
            if (Sport != PlanSport.Run) throw new PlanException.Invalid($"Step {ordinal}: a bike step's length is a time, like 5:00");
            length = $"\"untilMiles\": {Miles.Format(until)}";
        }
        else if (Meters.Parse(step.Duration) is double meters)
        {
            if (Sport != PlanSport.Run) throw new PlanException.Invalid($"Step {ordinal}: a bike step's length is a time, like 5:00");
            length = $"\"meters\": {Meters.Format(meters)}";
        }
        else if ((Miles.Parse(step.Duration) ?? (step.Miles ? Miles.ParseNumber(step.Duration) : null)) is double miles)
        {
            if (Sport != PlanSport.Run) throw new PlanException.Invalid($"Step {ordinal}: a bike step's length is a time, like 5:00");
            length = $"\"miles\": {Miles.Format(miles)}";
        }
        else if (!step.Miles && Durations.Parse(step.Duration) is int seconds)
        {
            length = $"\"seconds\": {seconds}";
        }
        else if (step.Miles)
        {
            throw new PlanException.Invalid($"Step {ordinal}: \"{step.Duration}\" is not a distance like 1.5 or 0.25");
        }
        else
        {
            var examples = Sport == PlanSport.Run ? "5:00, 1:30:00, 1.5 mi, 400 m or to 9 mi" : "5:00 or 1:30:00";
            throw new PlanException.Invalid($"Step {ordinal}: \"{step.Duration}\" is not a length like {examples}");
        }
        var fields = new List<string>();
        var name = step.Name.Trim();
        if (name.Length > 0) fields.Add($"\"name\": {Quoted(name)}");
        fields.Add(length);
        if (Sport == PlanSport.Bike)
        {
            if (!int.TryParse(step.Watts.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var watts))
            {
                throw new PlanException.Invalid($"Step {ordinal}: \"{step.Watts}\" is not a number of watts");
            }
            fields.Add($"\"watts\": {watts}");
            if (step.Ramp)
            {
                if (!int.TryParse(step.ToWatts.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var to))
                {
                    throw new PlanException.Invalid($"Step {ordinal}: the ramp needs an end in watts");
                }
                fields.Add($"\"toWatts\": {to}");
            }
            // Bike plans hold ERG unless told otherwise, so only a free-ride step says so.
            if (!step.Erg) fields.Add("\"erg\": false");
        }
        else
        {
            fields.Add($"\"pace\": {Quoted(step.Pace.Trim())}");
            if (step.Ramp) fields.Add($"\"toPace\": {Quoted(step.ToPace.Trim())}");
        }
        return "{ " + string.Join(", ", fields) + " }";
    }

    private static string Quoted(string text) => JsonSerializer.Serialize(text);

    private sealed class RawStep
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("seconds")] public double? Seconds { get; set; }
        [JsonPropertyName("miles")] public double? Miles { get; set; }
        [JsonPropertyName("meters")] public double? Meters { get; set; }
        [JsonPropertyName("untilMiles")] public double? UntilMiles { get; set; }
        [JsonPropertyName("watts")] public double? Watts { get; set; }
        [JsonPropertyName("toWatts")] public double? ToWatts { get; set; }
        [JsonPropertyName("pace")] public string? Pace { get; set; }
        [JsonPropertyName("toPace")] public string? ToPace { get; set; }
        [JsonPropertyName("erg")] public bool? Erg { get; set; }
        [JsonPropertyName("repeat")] public int? Repeat { get; set; }
        [JsonPropertyName("steps")] public List<RawStep>? Steps { get; set; }
    }

    private sealed class RawPlan
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("sport")] public string? Sport { get; set; }
        [JsonPropertyName("erg")] public bool? Erg { get; set; }
        [JsonPropertyName("hideClock")] public bool? HideClock { get; set; }
        [JsonPropertyName("steps")] public List<RawStep> Steps { get; set; } = new();
    }

    /// <summary>Reads a plan file back into the editor. The core has already accepted it, so this only has to map the fields.</summary>
    public static DraftPlan? From(string json)
    {
        RawPlan? raw;
        try
        {
            raw = JsonSerializer.Deserialize<RawPlan>(json);
        }
        catch (JsonException)
        {
            return null;
        }
        if (raw == null) return null;
        var ergDefault = raw.Erg ?? true;
        DraftStep Step(RawStep s)
        {
            // Metres stay metres, written out with their unit like "1.5 mi" in a timed step.
            var length = s.UntilMiles is double until ? "to " + Miles.Format(until) + " mi"
                : s.Meters is double meters ? Meters.Format(meters) + " m"
                : s.Miles is double miles ? Miles.Format(miles) : Durations.Format((int)(s.Seconds ?? 0));
            var step = new DraftStep { Name = s.Name ?? "", Duration = length, Miles = s.Miles != null };
            if (s.Watts is double watts) step.Watts = ((int)watts).ToString(CultureInfo.InvariantCulture);
            if (s.Pace is string pace) step.Pace = pace;
            if (s.ToWatts is double toWatts) { step.ToWatts = ((int)toWatts).ToString(CultureInfo.InvariantCulture); step.Ramp = true; }
            if (s.ToPace is string toPace) { step.ToPace = toPace; step.Ramp = true; }
            step.Erg = s.Erg ?? ergDefault;
            return step;
        }
        return new DraftPlan
        {
            Name = raw.Name ?? "",
            Sport = raw.Sport == "run" ? PlanSport.Run : PlanSport.Bike,
            HideClock = raw.HideClock ?? false,
            Entries = raw.Steps.Select(entry => entry.Repeat is int count
                ? new DraftEntry((entry.Steps ?? new()).Select(Step).ToArray()) { IsBlock = true, RepeatCount = count.ToString(CultureInfo.InvariantCulture) }
                : new DraftEntry(Step(entry))).ToList(),
        };
    }
}

/// <summary>A plain step, or a repeat block of steps. One level of nesting only, as in the format.</summary>
sealed class DraftEntry
{
    public DraftEntry(params DraftStep[] steps) => Steps = steps.ToList();
    public bool IsBlock;
    public string RepeatCount = "3";
    public List<DraftStep> Steps;

    /// <summary>Copies get fresh steps, so the two rows edit independently.</summary>
    public DraftEntry Copy() => new(Steps.Select(s => s.Copy()).ToArray()) { IsBlock = IsBlock, RepeatCount = RepeatCount };
}

/// <summary>Both a bike target and a run target are kept, so switching sport back and forth loses nothing.</summary>
sealed class DraftStep
{
    public string Name = "";
    public string Duration = "5:00";
    public string Watts = "150";
    public string ToWatts = "";
    public string Pace = "9:30";
    public string ToPace = "";
    public bool Ramp;
    public bool Erg = true;
    /// <summary>A run step measured by distance: Duration then holds miles ("1.5").</summary>
    public bool Miles;

    public DraftStep Copy() => (DraftStep)MemberwiseClone();

    /// <summary>
    /// Flips a run step between a time and a distance, converting its length at its pace so
    /// the step stays about as long. A length or pace that doesn't read is left as typed.
    /// </summary>
    public void ToggleMiles()
    {
        if (Durations.Parse(Pace) is int secondsPerMile && secondsPerMile > 0)
        {
            if (Miles && (Trainpane.Miles.Parse(Duration) ?? Trainpane.Miles.ParseNumber(Duration)) is double distance)
            {
                Duration = Durations.Format((int)Math.Round(distance * secondsPerMile));
            }
            else if (!Miles && Durations.Parse(Duration) is int seconds)
            {
                Duration = Trainpane.Miles.Format(Math.Round((double)seconds / secondsPerMile, 2));
            }
        }
        Miles = !Miles;
    }
}

static class Durations
{
    /// <summary>"45" is minutes; "m:ss" and "h:mm:ss" read as a clock.</summary>
    public static int? Parse(string text)
    {
        var parts = text.Trim().Split(':');
        var numbers = new List<int>();
        foreach (var part in parts)
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return null;
            numbers.Add(number);
        }
        return numbers.Count switch
        {
            1 => numbers[0] * 60,
            2 when numbers[1] < 60 => numbers[0] * 60 + numbers[1],
            3 when numbers[1] < 60 && numbers[2] < 60 => numbers[0] * 3600 + numbers[1] * 60 + numbers[2],
            _ => null,
        };
    }

    public static string Format(int seconds)
    {
        int h = seconds / 3600, m = seconds % 3600 / 60, s = seconds % 60;
        return h > 0 ? $"{h}:{m:00}:{s:00}" : $"{m}:{s:00}";
    }
}

static class Miles
{
    public const double MetersPerMile = 1609.344;

    /// <summary>A distance: "1.5 mi", ".25mi" or "2 miles". In a step set to time a bare number is minutes, so a distance typed there says so.</summary>
    public static double? Parse(string text)
    {
        var number = text.Trim().ToLowerInvariant();
        var unit = new[] { "miles", "mile", "mi" }.FirstOrDefault(number.EndsWith);
        if (unit == null) return null;
        return ParseNumber(number[..^unit.Length]);
    }

    /// <summary>A step run until the workout reaches a distance: "to 9 mi" or "to 9".</summary>
    public static double? ParseUntil(string text)
    {
        var lowered = text.Trim().ToLowerInvariant();
        if (!lowered.StartsWith("to ")) return null;
        var rest = lowered[3..];
        return Parse(rest) ?? ParseNumber(rest);
    }

    /// <summary>A bare number of miles, for a step set to miles: "1.5", ".25".</summary>
    public static double? ParseNumber(string text) =>
        double.TryParse(text.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var miles)
            && double.IsFinite(miles) ? miles : null;

    /// <summary>Up to three decimals, without trailing zeros: 1, 0.5, 0.125.</summary>
    public static string Format(double miles) => miles.ToString("0.###", CultureInfo.InvariantCulture);
}

static class Meters
{
    /// <summary>A distance in metres, for track reps: "400 m", "800m" or "1000 meters".</summary>
    public static double? Parse(string text)
    {
        var number = text.Trim().ToLowerInvariant();
        var unit = new[] { "meters", "metres", "meter", "metre", "m" }.FirstOrDefault(number.EndsWith);
        if (unit == null) return null;
        return Miles.ParseNumber(number[..^unit.Length]);
    }

    /// <summary>Whole metres, or one decimal when there is one: 400, 402.3.</summary>
    public static string Format(double meters) => meters.ToString("0.#", CultureInfo.InvariantCulture);
}

/// <summary>
/// The creator is its own window, most of the screen, rather than a movable panel: it is
/// for sitting down and writing a plan, not for glancing at mid-workout.
/// </summary>
sealed class WorkoutCreatorWindow : Window
{
    private static WorkoutCreatorWindow? open;

    /// <summary>With <paramref name="editing"/>, the creator opens that library file.</summary>
    public static void Show(Window owner, SensorStore sensors, string? editing = null)
    {
        if (open != null)
        {
            open.Activate();
            if (editing != null) open.LoadFile(editing);
            return;
        }
        var area = SystemParameters.WorkArea;
        open = new WorkoutCreatorWindow(sensors)
        {
            Width = Math.Max(860, area.Width * 0.88),
            Height = Math.Max(580, area.Height * 0.88),
        };
        open.Closed += (_, _) => open = null;
        open.Show();
        if (editing != null) open.LoadFile(editing);
        SessionLog.Shared.Info("creator", "Opened the workout creator");
    }

    private readonly SensorStore sensors;
    private DraftPlan draft = new();
    /// <summary>The library file being edited, so saving it again does not ask to overwrite.</summary>
    private string? filePath;
    private string status = "";

    private readonly TextBox nameField;
    private readonly StackPanel sportKeys = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, 0, 0) };
    private readonly TextBlock summary = Theme.Text("", 12, Theme.Brush(Theme.Amber), FontWeights.Black);
    private readonly PlanProfile profile = new() { Height = 190 };
    private readonly Grid columns = new();
    private readonly StackPanel rows = new();
    private readonly TextBlock verdict = Theme.Text("", 11, Theme.Brush(Theme.Lime), FontWeights.Black);
    private readonly StackPanel actions = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel headerKeys = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel library = new();
    private (string Json, WorkoutPlan Plan)? valid;

    private static readonly double[] Widths = { 34, 200, 90, 90, 150, 70 };
    /// <summary>A run's length column also holds the time/miles key.</summary>
    private const double RunLengthWidth = 140;

    private WorkoutCreatorWindow(SensorStore sensors)
    {
        this.sensors = sensors;
        Title = "Workout Creator";
        Icon = AppIcon.Image;
        MinWidth = 820;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Theme.Brush(Theme.Void);

        nameField = Forms.Field("Workout name", draft.Name, 16);
        nameField.Width = 380;
        nameField.TextChanged += (_, _) => { draft.Name = nameField.Text; Validate(); };

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        DockPanel.SetDock(headerKeys, Dock.Right);
        header.Children.Add(headerKeys);
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(nameField);
        left.Children.Add(sportKeys);
        summary.VerticalAlignment = VerticalAlignment.Center;
        summary.Margin = new Thickness(12, 0, 0, 0);
        left.Children.Add(summary);
        header.Children.Add(left);

        var chart = Theme.PixelBox(profile, Theme.PanelDark, Theme.Ink.Opacity(0.3), padding: new Thickness(0));
        chart.Margin = new Thickness(0, 0, 0, 14);

        var footer = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        DockPanel.SetDock(actions, Dock.Right);
        footer.Children.Add(actions);
        verdict.VerticalAlignment = VerticalAlignment.Center;
        verdict.TextWrapping = TextWrapping.Wrap;
        verdict.TextTrimming = TextTrimming.None;
        footer.Children.Add(verdict);

        columns.Margin = new Thickness(0, 0, 0, 8);
        var scroller = new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        // Every plan in the library: pick one to edit it, ✕ to delete it.
        var side = new DockPanel { Width = 220, Margin = new Thickness(0, 0, 20, 0) };
        var libraryTitle = Theme.Text("LIBRARY", 9, Theme.InkFaint, FontWeights.Black);
        libraryTitle.Margin = new Thickness(0, 0, 0, 8);
        DockPanel.SetDock(libraryTitle, Dock.Top);
        side.Children.Add(libraryTitle);
        side.Children.Add(new ScrollViewer { Content = library, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        var outer = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(side, Dock.Left);
        outer.Children.Add(side);
        var root = new DockPanel();
        outer.Children.Add(root);
        foreach (var (element, dock) in new (UIElement, Dock)[] { (header, Dock.Top), (chart, Dock.Top), (columns, Dock.Top), (footer, Dock.Bottom) })
        {
            DockPanel.SetDock(element, dock);
            root.Children.Add(element);
        }
        root.Children.Add(scroller);
        Content = outer;

        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && valid is { } result)
            {
                Save(result.Json);
                args.Handled = true;
            }
        };
        sensors.Changed += BuildActions;
        Closed += (_, _) => sensors.Changed -= BuildActions;
        Rebuild();
        BuildLibrary();
    }

    private void Load(DraftPlan plan, string? path, string message)
    {
        draft = plan;
        filePath = path;
        status = message;
        nameField.Text = plan.Name;
        Rebuild();
        BuildLibrary();
    }

    /// <summary>The library column and the header keys, which change with the file being edited.</summary>
    private void BuildLibrary()
    {
        headerKeys.Children.Clear();
        headerKeys.Children.Add(new ChromeButton("New", "＋", click: () => Load(new DraftPlan(), null, "")));
        if (filePath is { } current)
            headerKeys.Children.Add(new ChromeButton("Delete", "✕", click: () => Delete(current)) { Margin = new Thickness(8, 0, 0, 0) });
        headerKeys.Children.Add(new ChromeButton("Open…", "▸", click: OpenFile) { Margin = new Thickness(8, 0, 0, 0) });
        headerKeys.Children.Add(new ChromeButton("Guide", "↗", click: () => Shell.Open("https://trainpane.com/workouts/")) { Margin = new Thickness(8, 0, 0, 0) });

        library.Children.Clear();
        var files = PlanLibrary.List();
        if (files.Length == 0) library.Children.Add(Theme.Text("NO SAVED PLANS YET", 9, Theme.InkFaint, FontWeights.Heavy));
        foreach (var path in files)
        {
            var selected = string.Equals(path, filePath, StringComparison.OrdinalIgnoreCase);
            var name = Theme.Text(Path.GetFileNameWithoutExtension(path), 11, selected ? Theme.Brush(Theme.PanelDark) : Theme.Brush(Theme.Ink), FontWeights.Heavy);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            var pick = new Border
            {
                Child = name,
                Padding = new Thickness(7, 5, 7, 5),
                Background = selected ? Theme.Brush(Theme.Amber, 0.9) : Theme.Brush(Theme.Panel),
                BorderBrush = Theme.Brush(Theme.Ink, 0.3),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                ToolTip = $"Edit {Path.GetFileName(path)}",
            };
            pick.MouseLeftButtonUp += (_, args) =>
            {
                args.Handled = true;
                LoadFile(path);
            };
            var remove = SmallKey("✕", false, () => Delete(path));
            remove.Margin = new Thickness(4, 0, 0, 0);
            remove.ToolTip = $"Delete {Path.GetFileName(path)}";
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            row.Children.Add(pick);
            library.Children.Add(row);
        }
    }

    /// <summary>
    /// To the Recycle Bin, after asking. The editor keeps the plan, unsaved, so it can also be
    /// saved straight back.
    /// </summary>
    private void Delete(string path)
    {
        var choice = Dialogs.Ask(this, $"Delete {Path.GetFileNameWithoutExtension(path)}?", "The plan moves to the Recycle Bin.",
            new[] { "Delete", "Cancel" }, new[] { Theme.Red });
        if (choice != 0) return;
        try
        {
            PlanLibrary.Recycle(path);
            SessionLog.Shared.Info("creator", $"Deleted {path}");
            if (string.Equals(path, filePath, StringComparison.OrdinalIgnoreCase))
            {
                filePath = null;
                status = $"Deleted {Path.GetFileName(path)}";
                Validate();
            }
        }
        catch (Exception error)
        {
            SessionLog.Shared.Error("creator", $"Cannot delete {path}: {error.Message}");
            Dialogs.Tell(this, "Cannot delete the plan", error.Message);
        }
        BuildLibrary();
    }

    /// <summary>Rebuilds the step rows: after a structural change, never while typing.</summary>
    private void Rebuild()
    {
        sportKeys.Children.Clear();
        foreach (var (title, sport, glyph) in new[] { ("Bike", PlanSport.Bike, "◍"), ("Run", PlanSport.Run, "▷") })
        {
            sportKeys.Children.Add(new ChromeButton(title, glyph, draft.Sport == sport ? Theme.Cyan : null, click: () =>
            {
                draft.SwitchSport(sport);
                Rebuild();
            })
            { Margin = new Thickness(0, 0, 6, 0) });
        }
        // Lit when on, like the sport keys: the workout keeps its clock out of sight.
        sportKeys.Children.Add(new ChromeButton("Hide clock", "◌", draft.HideClock ? Theme.Cyan : null, click: () =>
        {
            draft.HideClock = !draft.HideClock;
            Rebuild();
        })
        { Margin = new Thickness(6, 0, 0, 0), ToolTip = "Hide the time and distance left while the workout runs; hold SHOW on the Plan pane to peek" });

        var bike = draft.Sport == PlanSport.Bike;
        columns.Children.Clear();
        columns.Children.Add(Row(new[] { "#", "Name", bike ? "Length" : "Time or miles", bike ? "Watts" : "Pace /mi", "Ramp to", bike ? "ERG" : "" }
            .Select(title => (UIElement)Theme.Text(title, 9, Theme.InkFaint, FontWeights.Black)).ToArray(), null, bike));

        rows.Children.Clear();
        var ordinal = 0;
        foreach (var entry in draft.Entries)
        {
            if (entry.IsBlock)
            {
                rows.Children.Add(Block(entry, ref ordinal));
            }
            else if (entry.Steps.Count > 0)
            {
                rows.Children.Add(StepRow(entry.Steps[0], ++ordinal, EntryControls(entry)));
            }
        }
        var add = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 8) };
        add.Children.Add(new ChromeButton("Step", "＋", Theme.Lime, click: () =>
        {
            draft.Entries.Add(new DraftEntry(NewStep()));
            Rebuild();
        }));
        add.Children.Add(new ChromeButton("Repeat block", "↻", Theme.Violet, click: () =>
        {
            draft.Entries.Add(new DraftEntry(NewStep("Work", "3:00", hard: true), NewStep("Recover", "2:00")) { IsBlock = true });
            Rebuild();
        })
        { Margin = new Thickness(8, 0, 0, 0) });
        rows.Children.Add(add);
        Validate();
    }

    private UIElement Block(DraftEntry entry, ref int ordinal)
    {
        var stack = new StackPanel();
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var controls = new StackPanel { Orientation = Orientation.Horizontal };
        controls.Children.Add(new ChromeButton("Step", "＋", click: () =>
        {
            entry.Steps.Add(NewStep());
            Rebuild();
        })
        { Margin = new Thickness(0, 0, 8, 0) });
        controls.Children.Add(EntryControls(entry));
        DockPanel.SetDock(controls, Dock.Right);
        head.Children.Add(controls);
        var label = new StackPanel { Orientation = Orientation.Horizontal };
        var title = Theme.Text("↻ Repeat", 11, Theme.Brush(Theme.Violet), FontWeights.Black);
        title.VerticalAlignment = VerticalAlignment.Center;
        label.Children.Add(title);
        var count = Field("3", entry.RepeatCount, value => entry.RepeatCount = value);
        count.Width = 50;
        count.Margin = new Thickness(8, 0, 8, 0);
        label.Children.Add(count);
        var times = Theme.Text("×", 12, Theme.Brush(Theme.Violet), FontWeights.Black);
        times.VerticalAlignment = VerticalAlignment.Center;
        label.Children.Add(times);
        head.Children.Add(label);
        stack.Children.Add(head);
        foreach (var step in entry.Steps)
        {
            var remove = SmallKey("✕", false, () =>
            {
                entry.Steps.Remove(step);
                if (entry.Steps.Count == 0) draft.Entries.Remove(entry);
                Rebuild();
            });
            stack.Children.Add(StepRow(step, ++ordinal, remove));
        }
        var outline = new Rectangle
        {
            Stroke = Theme.Brush(Theme.Violet, 0.6),
            StrokeThickness = 1.5,
            StrokeDashArray = new DoubleCollection { 5 / 1.5, 4 / 1.5 },
            IsHitTestVisible = false,
        };
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        grid.Children.Add(new Border { Child = stack, Padding = new Thickness(10) });
        grid.Children.Add(outline);
        return grid;
    }

    private UIElement StepRow(DraftStep step, int ordinal, UIElement controls)
    {
        var bike = draft.Sport == PlanSport.Bike;
        var name = Field("Name", step.Name, value => step.Name = value);
        UIElement length = Field(step.Miles ? "mi" : "m:ss", step.Duration, value => step.Duration = value);
        if (!bike)
        {
            // A run step is timed or measured in miles; the key flips it, converting the length.
            var field = (TextBox)length;
            field.Width = 78;
            var unit = SmallKey(step.Miles ? "MI" : "TIME", step.Miles, () => { step.ToggleMiles(); Rebuild(); });
            unit.Margin = new Thickness(6, 0, 0, 0);
            var cell = new StackPanel { Orientation = Orientation.Horizontal };
            cell.Children.Add(field);
            cell.Children.Add(unit);
            length = cell;
        }
        var target = bike ? Field("W", step.Watts, value => step.Watts = value) : Field("m:ss", step.Pace, value => step.Pace = value);
        var ramp = new StackPanel { Orientation = Orientation.Horizontal };
        ramp.Children.Add(SmallKey(step.Ramp ? "→" : "—", step.Ramp, () =>
        {
            step.Ramp = !step.Ramp;
            if (step.Ramp)
            {
                if (step.ToWatts.Length == 0) step.ToWatts = step.Watts;
                if (step.ToPace.Length == 0) step.ToPace = step.Pace;
            }
            Rebuild();
        }));
        if (step.Ramp)
        {
            var to = bike ? Field("W", step.ToWatts, value => step.ToWatts = value) : Field("m:ss", step.ToPace, value => step.ToPace = value);
            to.Width = 78;
            to.Margin = new Thickness(6, 0, 0, 0);
            ramp.Children.Add(to);
        }
        UIElement erg = bike ? SmallKey(step.Erg ? "ON" : "OFF", step.Erg, () => { step.Erg = !step.Erg; Rebuild(); }) : new Border();
        var number = Theme.Text(ordinal.ToString(CultureInfo.InvariantCulture), 11, Theme.InkMuted, FontWeights.Black);
        number.VerticalAlignment = VerticalAlignment.Center;
        var row = Row(new UIElement[] { number, name, length, target, ramp, erg }, controls, bike);
        row.Margin = new Thickness(0, 0, 0, 6);
        return row;
    }

    /// <summary>The fixed columns, then whatever controls the row has, pushed right.</summary>
    private static Grid Row(UIElement[] cells, UIElement? controls, bool bike)
    {
        var grid = new Grid();
        for (var index = 0; index < cells.Length; index++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(index == 2 && !bike ? RunLengthWidth : Widths[index]) });
            if (cells[index] is FrameworkElement element)
            {
                if (element is TextBox) element.Margin = new Thickness(0, 0, 12, 0);
                element.HorizontalAlignment = element is TextBox ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
            }
            Grid.SetColumn(cells[index], index);
            grid.Children.Add(cells[index]);
        }
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (controls is FrameworkElement end)
        {
            end.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(end, cells.Length);
            grid.Children.Add(end);
        }
        return grid;
    }

    /// <summary>Move, duplicate and delete for a top-level step or block.</summary>
    private UIElement EntryControls(DraftEntry entry)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(SmallKey("↑", false, () => Move(entry, -1)));
        row.Children.Add(SmallKey("↓", false, () => Move(entry, 1)));
        row.Children.Add(SmallKey("⧉", false, () =>
        {
            draft.Entries.Insert(draft.Entries.IndexOf(entry) + 1, entry.Copy());
            Rebuild();
        }));
        row.Children.Add(SmallKey("✕", false, () =>
        {
            draft.Entries.Remove(entry);
            Rebuild();
        }));
        return row;
    }

    private void Move(DraftEntry entry, int offset)
    {
        var index = draft.Entries.IndexOf(entry);
        var target = index + offset;
        if (index < 0 || target < 0 || target >= draft.Entries.Count) return;
        (draft.Entries[index], draft.Entries[target]) = (draft.Entries[target], draft.Entries[index]);
        Rebuild();
    }

    private static Border SmallKey(string title, bool lit, Action action)
    {
        var text = Theme.Text(title, 10, lit ? Theme.Brush(Theme.PanelDark) : Theme.InkMuted, FontWeights.Black);
        text.HorizontalAlignment = HorizontalAlignment.Center;
        var key = new Border
        {
            Child = text,
            MinWidth = 24,
            Padding = new Thickness(5, 4, 5, 4),
            Margin = new Thickness(0, 0, 4, 0),
            Background = lit ? Theme.Brush(Theme.Lime, 0.85) : Theme.Brush(Theme.Panel),
            BorderBrush = Theme.Brush(Theme.Ink, 0.3),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
        };
        key.MouseLeftButtonUp += (_, args) =>
        {
            args.Handled = true;
            action();
        };
        return key;
    }

    private TextBox Field(string placeholder, string text, Action<string> changed)
    {
        var field = Forms.Field(placeholder, text);
        field.TextChanged += (_, _) =>
        {
            changed(field.Text);
            Validate();
        };
        return field;
    }

    private static DraftStep NewStep(string name = "", string duration = "5:00", bool hard = false) => new()
    {
        Name = name,
        Duration = duration,
        Watts = hard ? "260" : "150",
        Pace = hard ? "7:30" : "9:30",
    };

    /// <summary>The file and the core's verdict on it, recomputed on every edit.</summary>
    private void Validate()
    {
        string? problem = null;
        valid?.Plan.Dispose();
        valid = null;
        try
        {
            var json = draft.Json();
            valid = (json, WorkoutPlan.FromJson(json, null));
        }
        catch (PlanException error)
        {
            problem = error.Message;
        }
        if (valid is { } result)
        {
            var steps = result.Plan.Steps();
            profile.Show(steps, draft.Sport);
            // Steps measured by distance count at their own pace, so the total is an estimate.
            var estimate = steps.Any(step => step.DistanceMeters != null) ? "≈ " : "";
            summary.Text = $"{estimate}{Durations.Format((int)result.Plan.TotalDuration())}  ·  {steps.Length} STEPS";
            verdict.Text = status.Length == 0 ? "✓ READY" : status.ToUpperInvariant();
            verdict.Foreground = Theme.Brush(Theme.Lime);
        }
        else
        {
            profile.Show(Array.Empty<PlanStep>(), draft.Sport);
            summary.Text = "";
            verdict.Text = "✕ " + (problem ?? "").ToUpperInvariant();
            verdict.Foreground = Theme.Brush(Theme.Red);
        }
        BuildActions();
    }

    private void BuildActions()
    {
        actions.Children.Clear();
        actions.Children.Add(new ChromeButton("Close", "✕", click: Close));
        if (valid is not { } result) return;
        actions.Children.Add(new ChromeButton("Save", "✓", Theme.Lime, "Ctrl+S", () => Save(result.Json)) { Margin = new Thickness(8, 0, 0, 0) });
        if (!sensors.Snapshot.WorkoutActive)
        {
            actions.Children.Add(new ChromeButton("Save & start", "▷", Theme.Amber, click: () =>
            {
                // Saving validates again, so the plan to start is the one after the save.
                if (valid is not { } before || !Save(before.Json) || valid is not { } current) return;
                // The plan is handed over, so the next edit must not dispose it.
                var plan = current.Plan;
                valid = null;
                sensors.StartWorkout(plan);
                Close();
            })
            { Margin = new Thickness(8, 0, 0, 0) });
        }
    }

    /// <summary>Into the plan library, named after the workout. Asks before replacing a different file of the same name.</summary>
    private bool Save(string json)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string(draft.Name.Trim().Select(c => invalid.Contains(c) ? '-' : c).ToArray());
        var path = Path.Combine(PlanLibrary.Directory, (name.Length == 0 ? "Workout" : name) + ".json");
        if (!string.Equals(path, filePath, StringComparison.OrdinalIgnoreCase) && File.Exists(path))
        {
            var choice = Dialogs.Ask(this, $"Replace {Path.GetFileName(path)}?", "A plan with this name is already in your library.",
                new[] { "Replace", "Cancel" }, new[] { Theme.Amber });
            if (choice != 0) return false;
        }
        try
        {
            Directory.CreateDirectory(PlanLibrary.Directory);
            File.WriteAllText(path, json, new UTF8Encoding(false));
            // A renamed plan moves: the file under its old name goes, rather than staying
            // behind as a second copy.
            if (filePath is { } previous && !string.Equals(previous, path, StringComparison.OrdinalIgnoreCase) && File.Exists(previous))
            {
                try
                {
                    File.Delete(previous);
                    SessionLog.Shared.Info("creator", $"Renamed {Path.GetFileName(previous)} to {Path.GetFileName(path)}");
                }
                catch (Exception error)
                {
                    SessionLog.Shared.Warn("creator", $"Cannot remove {previous} after renaming: {error.Message}");
                }
            }
            filePath = path;
            status = $"Saved to {Path.GetFileName(path)}";
            SessionLog.Shared.Info("creator", $"Saved {path}");
            Validate();
            BuildLibrary();
            return true;
        }
        catch (Exception error)
        {
            status = "";
            SessionLog.Shared.Error("creator", $"Cannot save {path}: {error.Message}");
            Dialogs.Tell(this, "Cannot save the plan", error.Message);
            return false;
        }
    }

    private void OpenFile()
    {
        Directory.CreateDirectory(PlanLibrary.Directory);
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Workout plans (*.json)|*.json",
            InitialDirectory = PlanLibrary.Directory,
        };
        if (dialog.ShowDialog(this) != true) return;
        LoadFile(dialog.FileName);
    }

    private void LoadFile(string path)
    {
        try
        {
            // The core checks the file first, so the editor only ever opens a valid plan.
            using var plan = PlanLibrary.Load(path);
            var loaded = DraftPlan.From(File.ReadAllText(path)) ?? throw new PlanException.Invalid($"Cannot read {Path.GetFileName(path)}");
            if (loaded.Name.Length == 0) loaded.Name = plan.Name();
            Load(loaded, path, $"Opened {Path.GetFileName(path)}");
        }
        catch (PlanException error)
        {
            Dialogs.Tell(this, "Cannot open the plan", error.Message);
        }
        catch (Exception error)
        {
            Dialogs.Tell(this, "Cannot open the plan", error.Message);
        }
    }

    /// <summary>
    /// The whole plan as a profile: time across, target up, ramps as slopes. Coloured by how
    /// hard each moment is relative to the plan's hardest.
    /// </summary>
    private sealed class PlanProfile : FrameworkElement
    {
        private PlanStep[] steps = Array.Empty<PlanStep>();
        private PlanSport sport;
        private static readonly Pen Edge = new(Theme.Brush(Theme.Void), 1);

        public void Show(PlanStep[] next, PlanSport kind)
        {
            steps = next;
            sport = kind;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext context)
        {
            context.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            if (steps.Length == 0) return;
            var last = steps[^1];
            var total = last.CumulativeStart + last.Duration;
            var peak = steps.Max(s => Math.Max(s.StartValue, s.EndValue)) * 1.15;
            if (total <= 0 || peak <= 0) return;
            const double inset = 12;
            var plot = new Rect(inset, inset, Math.Max(1, ActualWidth - inset * 2), Math.Max(1, ActualHeight - inset * 2 - 14));
            double X(double t) => plot.Left + plot.Width * t / total;
            double Y(double v) => plot.Bottom - plot.Height * v / peak;

            foreach (var step in steps)
            {
                var shape = new StreamGeometry();
                using (var g = shape.Open())
                {
                    g.BeginFigure(new Point(X(step.CumulativeStart), plot.Bottom), true, true);
                    g.LineTo(new Point(X(step.CumulativeStart), Y(step.StartValue)), true, false);
                    g.LineTo(new Point(X(step.CumulativeStart + step.Duration), Y(step.EndValue)), true, false);
                    g.LineTo(new Point(X(step.CumulativeStart + step.Duration), plot.Bottom), true, false);
                }
                var color = Intensity(Math.Max(step.StartValue, step.EndValue) / peak * 1.15);
                context.DrawGeometry(Theme.Brush(color, step.Erg || sport == PlanSport.Run ? 0.85 : 0.45), Edge, shape);
            }

            // A tick every 5 minutes, or every 10 or 15 on a long plan.
            var interval = total > 7200 ? 900.0 : total > 3600 ? 600.0 : 300.0;
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            for (var t = 0.0; t <= total + 0.5; t += interval)
            {
                var label = Label(Durations.Format((int)t), Theme.InkFaint, dpi);
                context.DrawText(label, new Point(X(t) - label.Width / 2, plot.Bottom + 3));
            }
            var peakLabel = sport == PlanSport.Bike
                ? $"{(int)(peak / 1.15)} W PEAK"
                : $"{Pace(peak / 1.15)} /MI FASTEST";
            var text = Label(peakLabel, Theme.InkMuted, dpi);
            context.DrawText(text, new Point(plot.Right - 4 - text.Width, plot.Top + 4));
        }

        private static FormattedText Label(string text, Brush brush, double dpi) =>
            new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(Theme.Pixel, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), 9, brush, dpi);

        private static Color Intensity(double value) => value switch
        {
            < 0.55 => Theme.Cyan,
            < 0.75 => Theme.Lime,
            < 0.9 => Theme.Amber,
            _ => Theme.Magenta,
        };

        private static string Pace(double mps)
        {
            if (mps <= 0) return "—";
            var seconds = (int)Math.Round(1609.344 / mps);
            return $"{seconds / 60}:{seconds % 60:00}";
        }
    }
}
