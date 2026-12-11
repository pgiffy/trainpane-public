using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using uniffi.trainpane;

namespace Trainpane;

/// <summary>
/// A top-down capture game. The rider moves at the speed their power holds and steers with
/// A/D (or ←/→) or a Zwift Ride's left and right controls. Leaving home ground lays a trail;
/// closing it captures everything inside. Bots ride the same board. The rules — movement,
/// trail, capture, the bots — are all in core/src/territory.rs; this reads the inputs and
/// draws the frames, 30 a second. The board is kept on the TrainPane server: loaded when
/// the panel opens, saved after ground changes hands and when it closes.
/// </summary>
sealed class TerritoryPanel : IExtraPanel
{
    private static readonly Size Size = new(360, 300);
    /// <summary>2000 × 2000 cells of 2 m: a 4 km square.</summary>
    private const uint BoardCells = 2000;
    /// <summary>W is a stand-in pedal for playing without a trainer; S coasts.</summary>
    private const double PedalWatts = 200;
    private const double HighlightSeconds = 1.5;
    /// <summary>Changed ground is saved at most this often while riding.</summary>
    private const double SaveEvery = 20;
    /// <summary>Full scale of the speed bar.</summary>
    private const double TopSpeedKmh = 60;

    private readonly SensorStore sensors;
    private readonly AccountStore account;
    private readonly TerritoryGame game = new(BoardCells, BoardCells);
    private readonly HashSet<Key> held = new();
    private readonly DispatcherTimer tick = new(DispatcherPriority.Render) { Interval = TimeSpan.FromSeconds(1.0 / 30) };
    private readonly Board board = new() { Width = Size.Width, Height = Size.Height, ClipToBounds = true };
    /// <summary>The leaderboard: everyone by ground held. Speed and ground ride with the arrows, drawn on the board.</summary>
    private readonly StackPanel standings = new();
    private readonly TextBlock sync = Theme.Text("", 7, Theme.InkFaint);
    private PanelConfig config;
    /// <summary>Rides loops on its own; steering still takes over while held. Remembered.</summary>
    private bool autopilot = Settings.GetBool("territory.autopilot");
    /// <summary>The Zwift Ride's press count last seen, so each new press toggles autopilot once.</summary>
    private int? ridePresses;
    private bool customizing;
    private readonly TextBlock help = Theme.Text("", 7, Theme.InkFaint);
    private TerritoryFrame? frame;
    private ulong? shownRevision;
    private double? captureAt, cutAt;
    private bool ready;
    /// <summary>Only a board that loaded (or was confirmed absent) is saved, so a failed load never overwrites the athlete's ground.</summary>
    private bool canSave;
    private bool saving;
    private ulong savedRevision;
    private double savedAt;

    private static readonly HashSet<Key> Keys = new() { Key.A, Key.S, Key.D, Key.W, Key.Left, Key.Right, Key.Up, Key.Down };

    public TerritoryPanel(SensorStore sensors, AccountStore account, GeometryStore geometry, Action onClose)
    {
        this.sensors = sensors;
        this.account = account;
        config = Config();
        var hud = new DockPanel { Margin = new Thickness(8), LastChildFill = false, IsHitTestVisible = false };
        var top = standings;
        DockPanel.SetDock(top, Dock.Top);
        var bottom = new StackPanel();
        bottom.Children.Add(sync);
        bottom.Children.Add(help);
        DockPanel.SetDock(bottom, Dock.Bottom);
        hud.Children.Add(top);
        hud.Children.Add(bottom);
        var body = new Grid { Width = Size.Width, Height = Size.Height, ClipToBounds = true };
        body.Children.Add(board);
        body.Children.Add(hud);
        Panel = new MovablePanel(config, () => geometry.Geometry, value => geometry.Geometry = value, body, onClose);
        tick.Tick += (_, _) => Step();
        tick.Start();
        Load();
        ShowAutopilot();
    }

    public MovablePanel Panel { get; }

    public void Refresh(bool customizing)
    {
        this.customizing = customizing;
        Panel.Update(config, customizing);
    }

    public void Close()
    {
        tick.Stop();
        held.Clear();
        // Where the rider stopped, even if no ground changed.
        Save(force: true);
    }

    /// <summary>Takes WASD and the arrow keys while the panel is open; the window skips this while something that types has focus.</summary>
    public bool HandleKey(Key key, bool down)
    {
        if (!Keys.Contains(key) || (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0) return false;
        if (down) held.Add(key); else held.Remove(key);
        return true;
    }

    /// <summary>A key released while another app has focus never arrives.</summary>
    public void LostFocus() => held.Clear();

    private PanelConfig Config() => new("Territory", "◩", Theme.Lime)
    {
        BaseSize = Size,
        Closable = true,
        Segments = new PanelSegments(new[] { "AUTO" }, autopilot ? 0 : -1, _ => ToggleAutopilot()),
    };

    private void ToggleAutopilot()
    {
        autopilot = !autopilot;
        Settings.Set("territory.autopilot", autopilot);
        ShowAutopilot();
    }

    private void ShowAutopilot()
    {
        config = Config();
        Panel.Update(config, customizing);
        help.Text = autopilot ? "Autopilot · A/D or Ride takes over · Ride Y off" : "A/D or Zwift Ride steer · W pedal · S coast · Ride Y auto";
    }

    /// <summary>Cells of ground, grouped: 12,480.</summary>
    public static string Count(uint cells) => cells.ToString("#,0", CultureInfo.InvariantCulture);

    /// <summary>Everyone by ground held, most first; the player wins a tie, as the core's rank does.</summary>
    private void ShowStandings(TerritoryFrame f)
    {
        var everyone = new List<(string Name, uint Cells, Brush Color, bool Player)> { ("You", f.OwnedCells, Theme.InkBrush, true) };
        foreach (var rider in f.Riders) everyone.Add((rider.Name, rider.OwnedCells, Board.RiderBrush(rider.Id), false));
        var ordered = everyone.Select((entry, index) => (entry, index))
            .OrderByDescending(x => x.entry.Cells).ThenBy(x => x.index).Select(x => x.entry).ToList();
        standings.Children.Clear();
        for (var place = 0; place < ordered.Count; place++)
        {
            var (name, cells, color, player) = ordered[place];
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 2) };
            var number = Theme.Text($"{place + 1}", 8, Theme.InkFaint, FontWeights.Black);
            number.Width = 10;
            number.TextAlignment = TextAlignment.Right;
            row.Children.Add(number);
            row.Children.Add(new Rectangle { Width = 6, Height = 6, Fill = color, Margin = new Thickness(5, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
            var label = Theme.Text(name.ToUpperInvariant(), 8, player ? Theme.Brush(Theme.Lime) : Theme.InkMuted, FontWeights.Black);
            label.Width = 34;
            row.Children.Add(label);
            var count = Theme.Text(Count(cells), 8, player ? Theme.Brush(Theme.Lime) : Theme.InkBrush, FontWeights.Black);
            count.Width = 44;
            count.TextAlignment = TextAlignment.Right;
            row.Children.Add(count);
            standings.Children.Add(row);
        }
    }

    private async void Load()
    {
        if (account.State != AccountState.SignedIn)
        {
            sync.Text = "SIGN IN TO KEEP YOUR GROUND";
            ready = true;
            return;
        }
        sync.Text = "LOADING YOUR BOARD…";
        try
        {
            if (await account.LoadTerritory() is byte[] saved) game.Load(saved);
            canSave = true;
            sync.Text = "SAVED TO YOUR ACCOUNT";
        }
        catch (Exception error)
        {
            SessionLog.Shared.Error("territory", $"Couldn't load the board: {error.Message}");
            sync.Text = "OFFLINE · NOT SAVING";
        }
        ready = true;
    }

    private async void Save(bool force = false)
    {
        if (!canSave || saving || frame is not TerritoryFrame f) return;
        var now = SensorStore.Now;
        if (!force && (f.Revision == savedRevision || now - savedAt < SaveEvery)) return;
        var revision = f.Revision;
        var snapshot = game.Snapshot();
        saving = true;
        savedAt = now;
        sync.Text = "SAVING…";
        try
        {
            await account.SaveTerritory(snapshot);
            savedRevision = revision;
            sync.Text = "SAVED TO YOUR ACCOUNT";
        }
        catch (Exception error)
        {
            SessionLog.Shared.Error("territory", $"Couldn't save the board: {error.Message}");
            sync.Text = "OFFLINE · NOT SAVING";
        }
        finally
        {
            saving = false;
        }
    }

    private void Step()
    {
        if (ridePresses is int seen && sensors.RideAutopilotPresses != seen) ToggleAutopilot();
        ridePresses = sensors.RideAutopilotPresses;
        if (!ready) return;
        var s = sensors.Snapshot;
        var now = SensorStore.Now;
        var power = s.HasPower ? s.PowerWatts : 0;
        if (held.Contains(Key.W) || held.Contains(Key.Up)) power = Math.Max(power, PedalWatts);
        if (held.Contains(Key.S) || held.Contains(Key.Down)) power = 0;
        var keys = (held.Contains(Key.D) || held.Contains(Key.Right) ? 1 : 0)
                   - (held.Contains(Key.A) || held.Contains(Key.Left) ? 1 : 0);
        var steer = (sbyte)Math.Clamp(keys + sensors.RideSteer, -1, 1);

        var next = game.Step(new TerritoryInput(now, power, steer, autopilot, Board.ViewWidth, Board.ViewHeight));
        if (frame is TerritoryFrame last)
        {
            if (next.Captures != last.Captures && next.Captures > 0) captureAt = now;
            if (next.TrailCuts != last.TrailCuts) cutAt = now;
        }
        frame = next;
        var highlight = captureAt is double at ? Math.Max(0, 1 - (now - at) / HighlightSeconds) : 0;
        var cutFlash = cutAt is double c ? Math.Max(0, 1 - (now - c) / HighlightSeconds) : 0;
        board.Show(next, highlight, cutFlash);
        // The leaderboard only changes when ground does.
        if (frame is null || next.Revision != shownRevision || standings.Children.Count == 0)
        {
            shownRevision = next.Revision;
            ShowStandings(next);
        }
        Save();
    }

    /// <summary>The board in runs of equal cells per row, so a frame is a few hundred rectangles rather than thousands.</summary>
    private sealed class Board : FrameworkElement
    {
        /// <summary>Board cells across the panel's width; the camera follows the rider.</summary>
        private const double ViewCells = 48;
        /// <summary>The window of board the core returns: the panel plus a cell of margin each way.</summary>
        public const uint ViewWidth = (uint)ViewCells + 2;
        public static readonly uint ViewHeight = (uint)Math.Ceiling(ViewCells * Size.Height / Size.Width) + 2;
        /// <summary>Grid lines every 8 cells (16 m) slide by as the rider moves, so speed shows even far from anyone's ground.</summary>
        private const double GridSpacing = 8;
        private TerritoryFrame? frame;
        private double highlight, cutFlash;
        private static readonly Brush PlateBrush = Theme.Brush(Theme.Void, 0.7);
        private static readonly Brush BarTrack = Theme.Brush(Theme.Ink, 0.15);
        private static readonly LinearGradientBrush BarFill = new(new GradientStopCollection
        {
            new(Theme.Cyan, 0), new(Theme.Lime, 0.5), new(Theme.Amber, 1),
        }, new Point(0, 0), new Point(1, 0));

        private static readonly Brush VoidBrush = Theme.Brush(Theme.Void);
        private static readonly Brush BoardBrush = Theme.Brush(Theme.PanelDark);
        private static readonly Pen GridPen = new(Theme.Brush(Theme.Ink, 0.07), 1);
        private static readonly Pen RiderPen = new(Theme.Brush(Theme.Magenta), 1.5);
        private static readonly Pen BotPen = new(VoidBrush, 1.5);
        /// <summary>The bots' colours, by owner id 2….</summary>
        private static readonly Color[] BotColors = { Theme.Amber, Theme.Violet, Theme.Orange, Theme.Red, Theme.Hex(0x3BFFB0) };

        private static Color OwnerColor(int owner) => owner == 1 ? Theme.Cyan : BotColors[(owner - 2) % BotColors.Length];

        private static readonly Brush[] Ground = Brushes(owner => Theme.Brush(OwnerColor(owner), owner == 1 ? 0.35 : 0.28));
        private static readonly Brush[] Trails = Brushes(owner => owner == 1 ? Theme.Brush(Theme.Magenta, 0.85) : Theme.Brush(OwnerColor(owner), 0.8));
        private static readonly Brush[] Riders = Brushes(owner => Theme.Brush(OwnerColor(owner)));
        private static readonly Pen[] Streaks = Array.ConvertAll(Brushes(owner => Theme.Brush(owner == 1 ? Theme.Ink : OwnerColor(owner), 0.45)),
            brush => new Pen(brush, 1.2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });

        private static Brush[] Brushes(Func<int, Brush> make)
        {
            var brushes = new Brush[16];
            for (var owner = 1; owner < brushes.Length; owner++) brushes[owner] = make(owner);
            return brushes;
        }

        public static Brush RiderBrush(int owner) => Riders[owner];

        public void Show(TerritoryFrame next, double glow, double cut)
        {
            frame = next;
            highlight = glow;
            cutFlash = cut;
            InvalidateVisual();
        }

        /// <summary>Text on a dark plate, centred under <paramref name="top"/>, so it reads over any ground. Returns its height.</summary>
        private double Label(DrawingContext context, string text, double size, Brush brush, Point top)
        {
            var label = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(Theme.Pixel, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), size, brush,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
            context.DrawRectangle(PlateBrush, null, new Rect(top.X - label.Width / 2 - 3, top.Y - 1, label.Width + 6, label.Height + 2));
            context.DrawText(label, new Point(top.X - label.Width / 2, top.Y));
            return label.Height;
        }

        protected override void OnRender(DrawingContext context)
        {
            var size = new Size(ActualWidth, ActualHeight);
            context.DrawRectangle(VoidBrush, null, new Rect(size));
            if (frame is not TerritoryFrame f) return;
            var cell = size.Width / ViewCells;
            var center = new Point(size.Width / 2, size.Height / 2);
            var origin = new Point(center.X - f.X * cell, center.Y - f.Y * cell);
            var boardRect = new Rect(origin.X, origin.Y, f.Width * cell, f.Height * cell);
            context.DrawRectangle(BoardBrush, null, boardRect);

            for (var gx = Math.Ceiling(f.ViewX / GridSpacing) * GridSpacing; gx <= f.ViewX + f.ViewWidth; gx += GridSpacing)
            {
                var x = origin.X + gx * cell;
                context.DrawLine(GridPen, new Point(x, Math.Max(0, boardRect.Top)), new Point(x, Math.Min(size.Height, boardRect.Bottom)));
            }
            for (var gy = Math.Ceiling(f.ViewY / GridSpacing) * GridSpacing; gy <= f.ViewY + f.ViewHeight; gy += GridSpacing)
            {
                var y = origin.Y + gy * cell;
                context.DrawLine(GridPen, new Point(Math.Max(0, boardRect.Left), y), new Point(Math.Min(size.Width, boardRect.Right), y));
            }

            int w = (int)f.ViewWidth, h = (int)f.ViewHeight;
            var captured = Theme.Brush(Theme.Lime, 0.35 + 0.6 * highlight);
            var cells = f.Cells;
            for (var row = 0; row < h; row++)
            {
                var col = 0;
                while (col < w)
                {
                    var value = cells[row * w + col];
                    var end = col + 1;
                    while (end < w && cells[row * w + end] == value) end++;
                    var owner = value & 0x0F;
                    if (owner != 0)
                    {
                        var brush = (value & 0x10) != 0 ? Trails[owner]
                            : (value & 0x20) != 0 && highlight > 0 ? captured
                            : Ground[owner];
                        // A hair of overlap hides the seams between runs.
                        context.DrawRectangle(brush, null, new Rect(origin.X + (f.ViewX + col) * cell, origin.Y + (f.ViewY + row) * cell, (end - col) * cell + 0.5, cell + 0.5));
                    }
                    col = end;
                }
            }

            foreach (var rider in f.Riders)
            {
                var at = new Point(origin.X + rider.X * cell, origin.Y + rider.Y * cell);
                if (at.X < -cell * 4 || at.X > size.Width + cell * 4 || at.Y < -cell * 4 || at.Y > size.Height + cell * 4) continue;
                DrawRider(context, at, rider.Heading, rider.SpeedMps, cell * 1.1, Riders[rider.Id], BotPen, Streaks[rider.Id], cell);
                Label(context, $"{rider.Name.ToUpperInvariant()} {Count(rider.OwnedCells)}", 7, Riders[rider.Id], new Point(at.X, at.Y + cell * 1.1 + 3));
            }
            DrawRider(context, center, f.Heading, f.SpeedMps, cell * 1.4, Theme.InkBrush, RiderPen, Streaks[1], cell);

            // The player's ground, speed and power under their arrow, with a speed bar, and
            // the capture and trail-cut flashes above it.
            var below = cell * 1.4 + 4;
            var line = center.Y + below;
            Label(context, Count(f.OwnedCells), 12, Theme.Brush(Theme.Lime), new Point(center.X, line));
            line += 16;
            var kmh = f.SpeedMps * 3.6;
            Label(context, $"{kmh.ToString("0", CultureInfo.InvariantCulture)} KM/H · {f.PowerWatts.ToString("0", CultureInfo.InvariantCulture)} W", 8, Theme.InkBrush, new Point(center.X, line));
            line += 13;
            context.DrawRectangle(BarTrack, null, new Rect(center.X - 30, line, 60, 3));
            context.DrawRectangle(BarFill, null, new Rect(center.X - 30, line, 60 * Math.Min(1, kmh / TopSpeedKmh), 3));
            var above = center.Y - below - 12;
            if (highlight > 0)
            {
                Label(context, $"+{f.LastCaptureCells} CAPTURED", 8, Theme.Brush(Theme.Amber, highlight), new Point(center.X, above));
                above -= 13;
            }
            if (cutFlash > 0) Label(context, "TRAIL CUT", 8, Theme.Brush(Theme.Magenta, cutFlash), new Point(center.X, above));
        }

        /// <summary>An arrow along the heading, with speed lines behind it as long as the speed is high.</summary>
        private static void DrawRider(DrawingContext context, Point at, double heading, double speedMps, double r, Brush fill, Pen stroke, Pen streakPen, double cell)
        {
            var transform = new TransformGroup();
            transform.Children.Add(new RotateTransform(heading * 180 / Math.PI));
            transform.Children.Add(new TranslateTransform(at.X, at.Y));
            // About 3.5 cells of streak at 34 km/h.
            var streak = speedMps * cell * 0.38;
            if (streak > 0.5)
            {
                context.PushTransform(transform);
                foreach (var offset in new[] { -0.45, 0.0, 0.45 })
                {
                    var length = streak * (offset == 0 ? 1 : 0.7);
                    context.DrawLine(streakPen, new Point(-r * 0.6, r * offset), new Point(-r * 0.6 - length, r * offset));
                }
                context.Pop();
            }
            var arrow = new StreamGeometry();
            using (var g = arrow.Open())
            {
                g.BeginFigure(new Point(r, 0), true, true);
                g.LineTo(new Point(-r * 0.7, r * 0.65), true, false);
                g.LineTo(new Point(-r * 0.35, 0), true, false);
                g.LineTo(new Point(-r * 0.7, -r * 0.65), true, false);
            }
            arrow.Transform = transform;
            context.DrawGeometry(fill, stroke, arrow);
        }
    }
}
