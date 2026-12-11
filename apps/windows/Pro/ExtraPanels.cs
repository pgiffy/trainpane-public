using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Trainpane;

/// <summary>An optional panel in the canvas: its movable box, refreshed with the window.</summary>
interface IExtraPanel
{
    MovablePanel Panel { get; }
    void Refresh(bool customizing);
    void Close();
}

/// <summary>
/// Freeform drawing surface. The strokes are scratch space that clears when the panel is
/// closed, and the box position is not persisted — nothing here is worth keeping.
/// </summary>
sealed class WhiteboardPanel : IExtraPanel
{
    private static readonly Size Size = new(420, 300);
    private PanelState geometry = new(0.5, 0.55);
    private readonly InkCanvas ink;
    private readonly ChromeButton pencil;
    private readonly ChromeButton eraser;
    private readonly PanelConfig config;

    public WhiteboardPanel(Action onClose)
    {
        ink = new InkCanvas
        {
            Width = Size.Width,
            Height = 220,
            Background = Theme.Brush(Theme.Void),
            EraserShape = new EllipseStylusShape(26, 26),
            Cursor = Cursors.Pen,
        };
        ink.DefaultDrawingAttributes = new DrawingAttributes
        {
            Color = Theme.Cyan,
            Width = 3,
            Height = 3,
            FitToCurve = true,
            StylusTip = StylusTip.Ellipse,
        };
        pencil = new ChromeButton("Pencil", "✎", Theme.Violet);
        eraser = new ChromeButton("Eraser", "▭") { Margin = new Thickness(8, 0, 0, 0) };
        pencil.Click += () => Choose(InkCanvasEditingMode.Ink);
        eraser.Click += () => Choose(InkCanvasEditingMode.EraseByPoint);
        var clear = new ChromeButton("Clear", "↺") { HorizontalAlignment = HorizontalAlignment.Right };
        clear.Click += () => ink.Strokes.Clear();
        var toolbar = new DockPanel { Background = Theme.Brush(Theme.PanelDark), LastChildFill = false };
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8) };
        tools.Children.Add(pencil);
        tools.Children.Add(eraser);
        DockPanel.SetDock(tools, Dock.Left);
        DockPanel.SetDock(clear, Dock.Right);
        clear.Margin = new Thickness(8);
        toolbar.Children.Add(tools);
        toolbar.Children.Add(clear);
        var body = new StackPanel();
        body.Children.Add(new Border { Child = ink, BorderBrush = Theme.Brush(Theme.Ink, 0.3), BorderThickness = new Thickness(1) });
        body.Children.Add(toolbar);
        config = new PanelConfig("Whiteboard", "✎", Theme.Violet) { BaseSize = Size, Closable = true };
        Panel = new MovablePanel(config, () => geometry, value => geometry = value, body, onClose);
    }

    public MovablePanel Panel { get; }

    private void Choose(InkCanvasEditingMode mode)
    {
        ink.EditingMode = mode;
        pencil.Tint = mode == InkCanvasEditingMode.Ink ? Theme.Violet : null;
        eraser.Tint = mode == InkCanvasEditingMode.EraseByPoint ? Theme.Violet : null;
        ink.Cursor = mode == InkCanvasEditingMode.Ink ? Cursors.Pen : Cursors.Cross;
    }

    public void Refresh(bool customizing)
    {
        Panel.Update(config, customizing);
        // While customizing, a drag on the board moves the panel instead of drawing.
        ink.IsHitTestVisible = !customizing;
    }

    public void Close() { }
}

/// <summary>Days to a target race. Name, date and position all persist.</summary>
sealed class RaceCountdownPanel : IExtraPanel
{
    private readonly RaceCountdownStore store;
    private readonly Border body = new() { Padding = new Thickness(12) };
    private readonly PanelConfig config = new("Race Day", "⚑", Theme.Amber) { BaseSize = new Size(260, 150), Closable = true };
    private bool editing;

    public RaceCountdownPanel(RaceCountdownStore store, Action onClose)
    {
        this.store = store;
        Panel = new MovablePanel(config, () => store.Geometry.Geometry, value => store.Geometry.Geometry = value, body, onClose);
        Build();
    }

    public MovablePanel Panel { get; }
    private DateTime shownDay = DateTime.Today;

    public void Refresh(bool customizing)
    {
        Panel.Update(config, customizing);
        // The count changes at midnight.
        if (!editing && shownDay != DateTime.Today) Build();
    }

    public void Close() { }

    private void Build()
    {
        shownDay = DateTime.Today;
        var stack = new StackPanel();
        if (editing || store.Date == null)
        {
            var name = Forms.Field("Race name", store.Name, 10);
            var date = new DatePicker
            {
                SelectedDate = store.Date ?? DateTime.Today,
                Margin = new Thickness(0, 8, 0, 8),
                FontFamily = Theme.Pixel,
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var save = new ChromeButton("Save", "✓", Theme.Lime);
            save.Click += () =>
            {
                store.Set(name.Text, date.SelectedDate ?? DateTime.Today);
                editing = false;
                Build();
            };
            row.Children.Add(save);
            if (store.Date != null)
            {
                var clear = new ChromeButton("Clear", "↺") { Margin = new Thickness(8, 0, 0, 0) };
                clear.Click += () =>
                {
                    store.Clear();
                    editing = false;
                    Build();
                };
                row.Children.Add(clear);
            }
            stack.Children.Add(name);
            stack.Children.Add(date);
            stack.Children.Add(row);
        }
        else
        {
            var days = (int)(store.Date.Value.Date - DateTime.Today).TotalDays;
            var label = days < 0 ? $"T+{-days}" : days == 0 ? "TODAY" : $"T-{days}";
            var color = days <= 0 ? Theme.Lime : Theme.Amber;
            stack.Children.Add(Theme.Text(store.Name.Length == 0 ? "Race" : store.Name, 10, Theme.InkFaint));
            var digits = Theme.Text(label, 26, Theme.Brush(color), FontWeights.Black);
            digits.Effect = Theme.Phosphor(color, 8);
            digits.Margin = new Thickness(0, 8, 0, 8);
            stack.Children.Add(digits);
            var edit = new ChromeButton("Edit", "✎");
            edit.Click += () =>
            {
                editing = true;
                Build();
            };
            stack.Children.Add(edit);
        }
        body.Child = stack;
    }
}

/// <summary>A floating browser. The last URL loaded persists, so reopening returns to the same page.</summary>
sealed class WebPagePanel : IExtraPanel
{
    private static readonly Size Size = new(480, 340);
    private readonly WebPageStore store;
    private readonly Border placeholder = new() { Width = Size.Width, Height = Size.Height, Background = Theme.Brush(Theme.Void) };
    private readonly TextBlock note = Theme.Text("", 9, Theme.InkFaint);
    private readonly HostedWebView web;
    private readonly TextBox address;
    private readonly ChromeButton back = new("Back", "◀");
    private readonly ChromeButton forward = new("Fwd", "▶") { Margin = new Thickness(6, 0, 0, 0) };
    private string pageTitle = "";
    private bool loading;
    private bool customizing;
    private bool failed;

    public WebPagePanel(WebPageStore store, Action onClose)
    {
        this.store = store;
        note.HorizontalAlignment = HorizontalAlignment.Center;
        note.VerticalAlignment = VerticalAlignment.Center;
        note.TextWrapping = TextWrapping.Wrap;
        placeholder.Child = note;
        web = new HostedWebView(placeholder);
        address = Forms.Field("URL or search", store.Url, 9);
        address.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Go();
        };
        var reload = new ChromeButton("Reload", "↺") { Margin = new Thickness(6, 0, 0, 0) };
        var go = new ChromeButton("Go", "→");
        back.Click += () => { if (web.View.CoreWebView2?.CanGoBack == true) web.View.CoreWebView2.GoBack(); };
        forward.Click += () => { if (web.View.CoreWebView2?.CanGoForward == true) web.View.CoreWebView2.GoForward(); };
        reload.Click += () => web.View.CoreWebView2?.Reload();
        go.Click += Go;
        var bar = new DockPanel { Background = Theme.Brush(Theme.PanelDark), Margin = new Thickness(0) };
        var keys = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 8, 6, 8) };
        keys.Children.Add(back);
        keys.Children.Add(forward);
        keys.Children.Add(reload);
        DockPanel.SetDock(keys, Dock.Left);
        go.Margin = new Thickness(6, 8, 8, 8);
        DockPanel.SetDock(go, Dock.Right);
        address.Margin = new Thickness(0, 8, 0, 8);
        address.VerticalContentAlignment = VerticalAlignment.Center;
        bar.Children.Add(keys);
        bar.Children.Add(go);
        bar.Children.Add(address);
        var body = new StackPanel();
        body.Children.Add(bar);
        body.Children.Add(placeholder);
        Panel = new MovablePanel(Config(), () => store.Geometry.Geometry, value => store.Geometry.Geometry = value, body, onClose);
        Start();
    }

    public MovablePanel Panel { get; }

    private PanelConfig Config() => new(pageTitle.Length == 0 ? "Web Page" : pageTitle + (loading ? " …" : ""), "⊞", Theme.Lime)
    {
        BaseSize = Size,
        Closable = true,
    };

    private async void Start()
    {
        try
        {
            var core = await web.Ready();
            core.NavigationStarting += (_, _) => { loading = true; Panel.Update(Config(), customizing); };
            core.NavigationCompleted += (_, _) =>
            {
                loading = false;
                back.IsEnabled = core.CanGoBack;
                forward.IsEnabled = core.CanGoForward;
                Panel.Update(Config(), customizing);
            };
            core.DocumentTitleChanged += (_, _) => { pageTitle = core.DocumentTitle; Panel.Update(Config(), customizing); };
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                core.Navigate(args.Uri);
            };
            if (store.Url.Length > 0) Load(store.Url);
        }
        catch (Exception error)
        {
            failed = true;
            note.Text = WebViews.RuntimeVersion == null ? "NEEDS THE MICROSOFT EDGE WEBVIEW2 RUNTIME" : error.Message.ToUpperInvariant();
            SessionLog.Shared.Error("web", $"Web page panel unavailable: {error.Message}");
            Refresh(customizing);
        }
        back.IsEnabled = false;
        forward.IsEnabled = false;
    }

    private void Go()
    {
        store.Url = address.Text;
        Load(address.Text);
    }

    /// <summary>Bare host names load as https://; anything with a scheme is left alone.</summary>
    private void Load(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || web.View.CoreWebView2 == null) return;
        var withScheme = trimmed.Contains("://") ? trimmed : "https://" + trimmed;
        if (!Uri.TryCreate(withScheme, UriKind.Absolute, out var url)) return;
        try { web.View.CoreWebView2.Navigate(url.ToString()); } catch (ArgumentException) { }
    }

    public void Refresh(bool customizing)
    {
        this.customizing = customizing;
        Panel.Update(Config(), customizing);
        // While customizing, the panel's own pixels show so the box can be dragged by its body.
        web.Wanted = !customizing && !failed;
        if (!failed) note.Text = customizing ? "◎ CUSTOMIZING" : "";
    }

    public void Close() => web.Close();
}

/// <summary>
/// A plain start/stop stopwatch, nothing to do with the workout clock. Time is an
/// accumulator plus the anchor of the running segment, always derived from the wall clock.
/// </summary>
sealed class StopwatchPanel : IExtraPanel
{
    private PanelState geometry = new(0.5, 0.5);
    private readonly PanelConfig config = new("Stopwatch", "◷", Theme.Cyan) { BaseSize = new Size(240, 150), Closable = true };
    private readonly TextBlock readout = Theme.Text("00:00.00", 30, Theme.Brush(Theme.Cyan), FontWeights.Black, upper: false);
    private readonly ChromeButton toggle = new("Start", "▶", Theme.Lime);
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1.0 / 30) };
    private TimeSpan accumulated;
    private DateTime? runStart;

    public StopwatchPanel(Action onClose)
    {
        readout.Effect = Theme.Phosphor(Theme.Cyan, 8);
        toggle.Click += Toggle;
        var reset = new ChromeButton("Reset", "↺") { Margin = new Thickness(8, 0, 0, 0) };
        reset.Click += Reset;
        var keys = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        keys.Children.Add(toggle);
        keys.Children.Add(reset);
        var body = new StackPanel { Margin = new Thickness(12) };
        body.Children.Add(readout);
        body.Children.Add(keys);
        Panel = new MovablePanel(config, () => geometry, value => geometry = value, body, onClose);
        timer.Tick += (_, _) => Show();
    }

    public MovablePanel Panel { get; }

    public void Refresh(bool customizing) => Panel.Update(config, customizing);

    public void Close() => timer.Stop();

    private TimeSpan Elapsed => accumulated + (runStart is DateTime start ? DateTime.UtcNow - start : TimeSpan.Zero);

    private void Toggle()
    {
        if (runStart is DateTime start)
        {
            accumulated += DateTime.UtcNow - start;
            runStart = null;
            timer.Stop();
        }
        else
        {
            runStart = DateTime.UtcNow;
            timer.Start();
        }
        toggle.Title = runStart == null ? "Start" : "Stop";
        toggle.Glyph = runStart == null ? "▶" : "■";
        toggle.Tint = runStart == null ? Theme.Lime : Theme.Amber;
        Show();
    }

    private void Reset()
    {
        if (runStart != null) Toggle();
        accumulated = TimeSpan.Zero;
        Show();
    }

    private void Show() => readout.Text = Format(Elapsed);

    /// <summary><c>mm:ss.cc</c>, growing an hours field only once the hour is passed.</summary>
    public static string Format(TimeSpan t)
    {
        var whole = (int)Math.Max(t.TotalSeconds, 0);
        var centis = (int)((Math.Max(t.TotalSeconds, 0) - whole) * 100);
        int hours = whole / 3600, minutes = whole % 3600 / 60, seconds = whole % 60;
        return hours > 0 ? $"{hours}:{minutes:00}:{seconds:00}.{centis:00}" : $"{minutes:00}:{seconds:00}.{centis:00}";
    }
}
