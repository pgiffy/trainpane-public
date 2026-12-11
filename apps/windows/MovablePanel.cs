using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Trainpane;

/// <summary>
/// Declarative description of a movable box's chrome. The container turns this into a
/// title bar with the right accessories and enables the requested interactions.
/// </summary>
sealed record PanelConfig(string Title, string Glyph, Color Tint)
{
    /// <summary>Unscaled reference size: <c>Width</c> fixes the box width; <c>Height</c> is the layout height when <c>FixedSize</c>.</summary>
    public Size BaseSize { get; init; } = Theme.PanelSize;
    /// <summary>Fixed box (telemetry tiles) vs. content-driven height (extras).</summary>
    public bool FixedSize { get; init; }
    public bool Resizable { get; init; } = true;
    /// <summary>Collapses into the minimized bar (telemetry). Extras use Closable instead.</summary>
    public bool Minimizable { get; init; }
    /// <summary>Next to minimize while customizing: takes the panel off the canvas entirely, into the Removed list.</summary>
    public bool Removable { get; init; }
    public bool Closable { get; init; }
    public PanelToggle? Toggle { get; init; }
    public PanelNudge? Nudge { get; init; }
    public PanelSegments? Segments { get; init; }
    public ClockPeek? Peek { get; init; }
    public PanelSection[] Sections { get; init; } = Array.Empty<PanelSection>();
}

/// <summary>
/// The one container every movable panel uses. Owns geometry (move, resize, scale), the
/// customize chrome, minimize or close, and the dropdown sections. Positions are fractions
/// of the canvas, so a panel keeps its place whatever the window's size. Content is
/// injected: telemetry tiles use <see cref="PanelReadout"/>, extras supply their own.
/// </summary>
sealed class MovablePanel : Canvas
{
    private enum Edge { Top, Bottom, Leading, Trailing, TopLeading, TopTrailing, BottomLeading, BottomTrailing }

    private readonly Func<PanelState> getGeometry;
    private readonly Action<PanelState> setGeometry;
    private readonly Action? onClose;
    private readonly Action? onRemove;
    private readonly Grid box = new();
    private readonly Border titleBackground = new() { IsHitTestVisible = false };
    private readonly TextBlock glyphText = Theme.Text("", 9, Theme.Brush(Theme.PanelDark), FontWeights.Black);
    private readonly TextBlock titleText = Theme.Text("", 9, Theme.Brush(Theme.PanelDark), FontWeights.Black);
    private readonly StackPanel accessories = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly Border cardBackground = new();
    private readonly Rectangle border = new() { IsHitTestVisible = false };
    private readonly Rectangle dashed = new() { IsHitTestVisible = false, Stroke = Theme.InkBrush, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 3 } };
    private readonly Grid handles = new();
    private readonly StackPanel dropdown = new();
    private readonly Border dropdownFrame = new();
    /// <summary>The dropdown and its own hard shadow, so the shadow runs down past the title card.</summary>
    private readonly Grid dropdownHost = new();
    private readonly ContentControl contentHost = new() { Focusable = false, IsTabStop = false };
    private readonly ScaleTransform scale = new();
    private readonly TranslateTransform drag = new();
    private readonly HashSet<string> openSections = new();
    private PanelConfig config;
    private string accessorySignature = "";
    private string sectionSignature = "";
    private bool customizing;
    private Size canvas;

    // Live gesture state, folded into the geometry when the gesture ends.
    private Point? dragStart;
    private Edge? resizing;
    private Point resizeStart;
    private Vector liveScale;
    private Vector liveCenter;

    public MovablePanel(PanelConfig config, Func<PanelState> getGeometry, Action<PanelState> setGeometry, UIElement content, Action? onClose = null, Action? onRemove = null)
    {
        this.config = config;
        this.getGeometry = getGeometry;
        this.setGeometry = setGeometry;
        this.onClose = onClose;
        this.onRemove = onRemove;
        contentHost.Content = content;

        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(drag);
        RenderTransform = group;

        box.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        box.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        // Hard offset shadow behind the card.
        var shadow = new Border { Background = Theme.Brush(Theme.Black, 0.7), Margin = new Thickness(5, 5, -5, -5), IsHitTestVisible = false };
        Grid.SetRowSpan(shadow, 2);
        Grid.SetRowSpan(cardBackground, 2);
        box.Children.Add(shadow);
        box.Children.Add(cardBackground);

        box.Children.Add(titleBackground);
        Grid.SetRow(contentHost, 1);
        box.Children.Add(contentHost);
        var scanlines = new Border { Background = Theme.Scanlines(), IsHitTestVisible = false };
        Grid.SetRowSpan(scanlines, 2);
        box.Children.Add(scanlines);
        Grid.SetRowSpan(border, 2);
        Grid.SetRowSpan(dashed, 2);
        box.Children.Add(border);
        box.Children.Add(dashed);
        Grid.SetRowSpan(handles, 2);
        box.Children.Add(handles);

        // The title's text sits above the resize handles but lets clicks through; only the
        // accessories take them, so a chip is never covered by the top handle.
        var titleRow = new DockPanel { Margin = new Thickness(7, 3, 4, 3), LastChildFill = true };
        glyphText.IsHitTestVisible = false;
        titleText.IsHitTestVisible = false;
        glyphText.Margin = new Thickness(0, 0, 4, 0);
        DockPanel.SetDock(glyphText, Dock.Left);
        DockPanel.SetDock(accessories, Dock.Right);
        titleRow.Children.Add(glyphText);
        titleRow.Children.Add(accessories);
        titleRow.Children.Add(titleText);
        box.Children.Add(titleRow);

        dropdownFrame.Child = dropdown;
        dropdownHost.Children.Add(new Border { Background = Theme.Brush(Theme.Black, 0.7), Margin = new Thickness(5, 5, -5, -5), IsHitTestVisible = false });
        dropdownHost.Children.Add(dropdownFrame);
        Children.Add(box);
        Children.Add(dropdownHost);

        box.MouseLeftButtonDown += BeginMove;
        box.MouseMove += (_, e) => Move(e);
        box.MouseLeftButtonUp += (_, e) => EndMove(e);
        box.MouseWheel += (_, e) =>
        {
            // Ctrl + wheel scales the panel while customizing: the stand-in for a trackpad pinch.
            if (!customizing || !config.Resizable || Keyboard.Modifiers != ModifierKeys.Control) return;
            e.Handled = true;
            var factor = e.Delta > 0 ? 1.06 : 1 / 1.06;
            var g = getGeometry();
            setGeometry(g with { ScaleX = PanelState.ClampScale(g.ScaleX * factor), ScaleY = PanelState.ClampScale(g.ScaleY * factor) });
            Arrange();
        };
        box.SizeChanged += (_, _) => Arrange();
        BuildHandles();
        Update(config, customizing: false);
    }

    public UIElement Content => (UIElement)contentHost.Content;

    /// <summary>Applies a new description (title, accessories, sections) and the customize state.</summary>
    public void Update(PanelConfig newConfig, bool customizing)
    {
        config = newConfig;
        var customizingChanged = this.customizing != customizing;
        this.customizing = customizing;
        glyphText.Text = config.Glyph;
        titleText.Text = config.Title.ToUpperInvariant();
        titleBackground.Background = Theme.Brush(config.Tint);
        box.Width = config.BaseSize.Width;
        if (config.FixedSize) box.Height = config.BaseSize.Height; else box.ClearValue(HeightProperty);
        cardBackground.Background = new LinearGradientBrush(Theme.Panel, Theme.PanelDark, 90);
        cardBackground.Child = new Border { Background = Theme.Brush(config.Tint, 0.10) };
        border.Stroke = Theme.Brush(config.Tint);
        border.StrokeThickness = customizing ? 3 : 2;
        dashed.Visibility = customizing ? Visibility.Visible : Visibility.Collapsed;
        handles.Visibility = customizing && config.Resizable ? Visibility.Visible : Visibility.Collapsed;
        box.Cursor = customizing ? Cursors.SizeAll : null;
        RebuildAccessories(customizingChanged);
        RebuildSections();
        Arrange();
    }

    /// <summary>Places the panel for a canvas of <paramref name="size"/>.</summary>
    public void Layout(Size size)
    {
        canvas = size;
        Arrange();
    }

    private void Arrange()
    {
        if (canvas.Width <= 0 || canvas.Height <= 0) return;
        var g = getGeometry();
        var width = config.BaseSize.Width;
        var height = config.FixedSize ? config.BaseSize.Height : Math.Max(box.ActualHeight, 1);
        var cx = g.X * canvas.Width + liveCenter.X;
        var cy = g.Y * canvas.Height + liveCenter.Y;
        SetLeft(this, cx - width / 2);
        SetTop(this, cy - height / 2);
        SetTop(dropdownHost, height);
        scale.CenterX = width / 2;
        scale.CenterY = height / 2;
        scale.ScaleX = PanelState.ClampScale(g.ScaleX + liveScale.X);
        scale.ScaleY = PanelState.ClampScale(g.ScaleY + liveScale.Y);
    }

    // MARK: Title bar accessories

    private void RebuildAccessories(bool force)
    {
        var signature = string.Join("|",
            config.Nudge != null,
            config.Segments == null ? "" : string.Join(",", config.Segments.Labels) + config.Segments.Selected,
            config.Peek != null,
            config.Toggle?.IsOn.ToString() ?? "",
            config.Closable, config.Minimizable && customizing, config.Removable && customizing);
        if (!force && signature == accessorySignature) return;
        accessorySignature = signature;
        accessories.Children.Clear();
        // Every chip reads the current config when pressed, so a refresh between press and
        // release never loses the action.
        if (config.Nudge != null)
        {
            accessories.Children.Add(Chip("−", false, () => config.Nudge?.Decrement()));
            accessories.Children.Add(Chip("+", false, () => config.Nudge?.Increment()));
        }
        if (config.Segments is PanelSegments segments)
        {
            for (var index = 0; index < segments.Labels.Length; index++)
            {
                var chosen = index;
                accessories.Children.Add(Chip(segments.Labels[index], index == segments.Selected, () => config.Segments?.Select(chosen)));
            }
        }
        if (config.Peek != null) accessories.Children.Add(PeekChip());
        if (config.Toggle is PanelToggle toggle)
        {
            accessories.Children.Add(Chip(toggle.IsOn ? "◉ ON" : "○ OFF", toggle.IsOn, () => config.Toggle?.Action()));
        }
        if (config.Closable)
        {
            accessories.Children.Add(CornerControl("✕", () => onClose?.Invoke()));
        }
        else if (customizing)
        {
            if (config.Minimizable)
            {
                var minimize = CornerControl("▁", () => setGeometry(getGeometry().MinimizedInPlace()));
                minimize.ToolTip = "Minimize";
                accessories.Children.Add(minimize);
            }
            if (config.Removable)
            {
                var remove = CornerControl("✕", () => onRemove?.Invoke());
                remove.ToolTip = "Remove (bring it back from Removed ▾)";
                accessories.Children.Add(remove);
            }
        }
    }

    private Border Chip(string label, bool lit, Action action)
    {
        var chip = new Border
        {
            Background = lit ? Theme.Brush(Theme.Lime) : Theme.Brush(Theme.Black, 0.35),
            BorderBrush = Theme.Brush(Theme.PanelDark, 0.55),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(label.Length > 1 ? 4 : 0, 1, label.Length > 1 ? 4 : 0, 1),
            MinWidth = 14,
            Margin = new Thickness(2, 0, 0, 0),
            Cursor = Cursors.Hand,
            Child = new TextBlock
            {
                Text = label,
                FontFamily = Theme.Pixel,
                FontSize = 8,
                FontWeight = FontWeights.Black,
                Foreground = lit ? Theme.Brush(Theme.PanelDark) : Theme.InkBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
            },
        };
        chip.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            action();
        };
        return chip;
    }

    /// <summary>
    /// SHOW: lit, and the clock back, for as long as the button is held. The pointer is
    /// captured so a release anywhere ends it, and losing the capture (the chip removed as
    /// the plan ends) ends it too. The held state isn't in the accessory signature, so
    /// pressing never rebuilds the chip out from under the pointer.
    /// </summary>
    private Border PeekChip()
    {
        Border? chip = null;
        void Light(bool held)
        {
            var label = (TextBlock)chip!.Child;
            label.Text = held ? "◉ SHOW" : "○ SHOW";
            label.Foreground = held ? Theme.Brush(Theme.PanelDark) : Theme.InkBrush;
            chip.Background = held ? Theme.Brush(Theme.Lime) : Theme.Brush(Theme.Black, 0.35);
            config.Peek?.Hold(held);
        }
        // Chip's own press handler marks the event handled, so the press is its action.
        chip = Chip("○ SHOW", false, () =>
        {
            chip!.CaptureMouse();
            Light(true);
        });
        chip.ToolTip = "Hold to show the time and distance left";
        chip.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            chip.ReleaseMouseCapture();
        };
        chip.LostMouseCapture += (_, _) => Light(false);
        return chip;
    }

    private Border CornerControl(string glyph, Action action)
    {
        var control = new Border
        {
            Width = 16,
            Height = 13,
            Margin = new Thickness(4, 0, 0, 0),
            Background = Theme.Brush(config.Tint),
            BorderBrush = Theme.Brush(Theme.PanelDark, 0.55),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Child = new TextBlock
            {
                Text = glyph,
                FontFamily = Theme.Pixel,
                FontSize = 9,
                FontWeight = FontWeights.Black,
                Foreground = Theme.Brush(Theme.PanelDark),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        control.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            action();
        };
        return control;
    }

    // MARK: Sections

    private void RebuildSections()
    {
        var signature = string.Join(";", config.Sections.Select(section =>
            $"{section.Id}:{section.Summary}:{openSections.Contains(section.Id)}:" +
            string.Join(",", section.Rows.Select(row => $"{row.Label}{row.Value}{row.State}"))));
        if (signature == sectionSignature) return;
        sectionSignature = signature;
        dropdown.Children.Clear();
        dropdownHost.Visibility = config.Sections.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (config.Sections.Length == 0) return;
        dropdownFrame.Width = config.BaseSize.Width;
        dropdownFrame.Background = Theme.Brush(Theme.PanelDark);
        dropdownFrame.BorderBrush = Theme.Brush(config.Tint);
        dropdownFrame.BorderThickness = new Thickness(2);
        foreach (var section in config.Sections) dropdown.Children.Add(SectionView(section));
    }

    private UIElement SectionView(PanelSection section)
    {
        const double rowHeight = 17;
        const int maxVisibleRows = 8;
        var isOpen = openSections.Contains(section.Id);
        var stack = new StackPanel();
        var header = new DockPanel { Background = Brushes.Transparent, Margin = new Thickness(8, 4, 8, 4), Cursor = Cursors.Hand };
        var arrow = Theme.Text(isOpen ? "▾" : "▸", 9, Theme.Brush(config.Tint), FontWeights.Black);
        arrow.Margin = new Thickness(0, 0, 5, 0);
        DockPanel.SetDock(arrow, Dock.Left);
        header.Children.Add(arrow);
        if (section.Summary.Length > 0)
        {
            var summary = Theme.Text(section.Summary, 9, Theme.InkMuted);
            DockPanel.SetDock(summary, Dock.Right);
            header.Children.Add(summary);
        }
        header.Children.Add(Theme.Text(section.Title, 9, Theme.InkBrush, FontWeights.Black));
        header.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (!openSections.Remove(section.Id)) openSections.Add(section.Id);
            RebuildSections();
        };
        stack.Children.Add(header);
        if (!isOpen) return stack;

        var rows = new StackPanel();
        FrameworkElement? current = null;
        foreach (var row in section.Rows)
        {
            var lit = row.State == SectionRowState.Current;
            var color = lit ? Theme.Brush(Theme.PanelDark) : row.State == SectionRowState.Done ? Theme.InkFaint : Theme.InkBrush;
            var line = new DockPanel { Height = rowHeight, Background = lit ? Theme.Brush(config.Tint) : Brushes.Transparent };
            var mark = Theme.Text(row.State == SectionRowState.Done ? "✓" : lit ? "▶" : "·", 9, color);
            mark.Width = 15;
            mark.Margin = new Thickness(8, 0, 0, 0);
            mark.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(mark, Dock.Left);
            var value = Theme.Text(row.Value, 9, color);
            value.Margin = new Thickness(4, 0, 8, 0);
            value.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(value, Dock.Right);
            var label = Theme.Text(row.Label, 9, color);
            label.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(mark);
            line.Children.Add(value);
            line.Children.Add(label);
            rows.Children.Add(line);
            if (lit) current = line;
        }
        var scroller = new ScrollViewer
        {
            Content = rows,
            Height = Math.Min(section.Rows.Length, maxVisibleRows) * rowHeight + 4,
            VerticalScrollBarVisibility = section.Rows.Length > maxVisibleRows ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
            BorderBrush = Theme.Brush(config.Tint, 0.5),
            BorderThickness = new Thickness(0, 1, 0, 0),
        };
        // Keeps the current step in the middle of a long list.
        scroller.Loaded += (_, _) =>
        {
            if (current == null) return;
            var index = rows.Children.IndexOf(current);
            scroller.ScrollToVerticalOffset(Math.Max(0, index * rowHeight - scroller.Height / 2 + rowHeight));
        };
        stack.Children.Add(scroller);
        return stack;
    }

    // MARK: Moving

    private void BeginMove(object sender, MouseButtonEventArgs e)
    {
        if (!customizing || e.Handled || Parent is not IInputElement layer) return;
        dragStart = e.GetPosition(layer);
        box.CaptureMouse();
        e.Handled = true;
    }

    private void Move(MouseEventArgs e)
    {
        if (dragStart is not Point start || Parent is not IInputElement layer) return;
        var now = e.GetPosition(layer);
        drag.X = now.X - start.X;
        drag.Y = now.Y - start.Y;
    }

    private void EndMove(MouseButtonEventArgs e)
    {
        if (dragStart is not Point start || Parent is not IInputElement layer) return;
        var now = e.GetPosition(layer);
        dragStart = null;
        box.ReleaseMouseCapture();
        drag.X = 0;
        drag.Y = 0;
        var g = getGeometry();
        if (canvas.Width > 0 && canvas.Height > 0)
        {
            setGeometry(g with
            {
                X = PanelState.Clamp01((g.X * canvas.Width + now.X - start.X) / canvas.Width),
                Y = PanelState.Clamp01((g.Y * canvas.Height + now.Y - start.Y) / canvas.Height),
            });
        }
        Arrange();
        e.Handled = true;
    }

    // MARK: Resizing

    private void BuildHandles()
    {
        const double edge = 12;
        const double corner = 20;
        void Add(Edge which, HorizontalAlignment h, VerticalAlignment v, double width, double height, Cursor cursor, Thickness margin = default)
        {
            var handle = new Rectangle
            {
                Fill = Brushes.Transparent,
                HorizontalAlignment = h,
                VerticalAlignment = v,
                Cursor = cursor,
                Margin = margin,
            };
            if (!double.IsNaN(width)) handle.Width = width;
            if (!double.IsNaN(height)) handle.Height = height;
            handle.MouseLeftButtonDown += (_, e) =>
            {
                if (Parent is not IInputElement layer) return;
                resizing = which;
                resizeStart = e.GetPosition(layer);
                handle.CaptureMouse();
                e.Handled = true;
            };
            handle.MouseMove += (_, e) =>
            {
                if (resizing != which || Parent is not IInputElement layer) return;
                (liveScale, liveCenter) = Live(which, e.GetPosition(layer) - resizeStart);
                Arrange();
            };
            handle.MouseLeftButtonUp += (_, e) =>
            {
                if (resizing != which || Parent is not IInputElement layer) return;
                var (dScale, dCenter) = Live(which, e.GetPosition(layer) - resizeStart);
                resizing = null;
                liveScale = default;
                liveCenter = default;
                handle.ReleaseMouseCapture();
                var g = getGeometry();
                if (canvas.Width > 0 && canvas.Height > 0)
                {
                    setGeometry(g with
                    {
                        X = PanelState.Clamp01((g.X * canvas.Width + dCenter.X) / canvas.Width),
                        Y = PanelState.Clamp01((g.Y * canvas.Height + dCenter.Y) / canvas.Height),
                        ScaleX = PanelState.ClampScale(g.ScaleX + dScale.X),
                        ScaleY = PanelState.ClampScale(g.ScaleY + dScale.Y),
                    });
                }
                Arrange();
                e.Handled = true;
            };
            handles.Children.Add(handle);
        }
        Add(Edge.Top, HorizontalAlignment.Stretch, VerticalAlignment.Top, double.NaN, edge, Cursors.SizeNS);
        Add(Edge.Bottom, HorizontalAlignment.Stretch, VerticalAlignment.Bottom, double.NaN, edge, Cursors.SizeNS);
        Add(Edge.Leading, HorizontalAlignment.Left, VerticalAlignment.Stretch, edge, double.NaN, Cursors.SizeWE);
        Add(Edge.Trailing, HorizontalAlignment.Right, VerticalAlignment.Stretch, edge, double.NaN, Cursors.SizeWE);
        Add(Edge.TopLeading, HorizontalAlignment.Left, VerticalAlignment.Top, corner, corner, Cursors.SizeNWSE);
        Add(Edge.TopTrailing, HorizontalAlignment.Right, VerticalAlignment.Top, corner, corner, Cursors.SizeNESW);
        Add(Edge.BottomLeading, HorizontalAlignment.Left, VerticalAlignment.Bottom, corner, corner, Cursors.SizeNESW);
        Add(Edge.BottomTrailing, HorizontalAlignment.Right, VerticalAlignment.Bottom, corner, corner, Cursors.SizeNWSE);
        // The top grips sit below the title bar, out of the close key's way and so past the
        // corner handles: each gets a corner handle of its own, centred on it.
        Add(Edge.TopLeading, HorizontalAlignment.Left, VerticalAlignment.Top, corner, corner, Cursors.SizeNWSE, new Thickness(0, 20, 0, 0));
        Add(Edge.TopTrailing, HorizontalAlignment.Right, VerticalAlignment.Top, corner, corner, Cursors.SizeNESW, new Thickness(0, 20, 0, 0));
        // Grips in the corners, so the handles can be found.
        foreach (var (h, v) in new[] { (HorizontalAlignment.Left, VerticalAlignment.Top), (HorizontalAlignment.Right, VerticalAlignment.Top),
                                       (HorizontalAlignment.Left, VerticalAlignment.Bottom), (HorizontalAlignment.Right, VerticalAlignment.Bottom) })
        {
            handles.Children.Add(new Rectangle
            {
                Width = 8,
                Height = 8,
                Fill = Theme.InkBrush,
                Stroke = Theme.Brush(Theme.PanelDark),
                StrokeThickness = 1,
                HorizontalAlignment = h,
                VerticalAlignment = v,
                Margin = new Thickness(4, 26, 4, 4),
                IsHitTestVisible = false,
            });
        }
    }

    /// <summary>
    /// Anchored resize: the grabbed edge tracks the cursor while the opposite edge stays
    /// fixed, so the centre shifts by half the applied size change.
    /// </summary>
    private (Vector Scale, Vector Center) Live(Edge edge, Vector translation)
    {
        var bw = Math.Max(config.BaseSize.Width, 1);
        var bh = Math.Max(config.FixedSize ? config.BaseSize.Height : box.ActualHeight, 1);
        double hs = edge is Edge.Leading or Edge.TopLeading or Edge.BottomLeading ? -1
            : edge is Edge.Trailing or Edge.TopTrailing or Edge.BottomTrailing ? 1 : 0;
        double vs = edge is Edge.Top or Edge.TopLeading or Edge.TopTrailing ? -1
            : edge is Edge.Bottom or Edge.BottomLeading or Edge.BottomTrailing ? 1 : 0;
        var g = getGeometry();
        var rawX = hs * translation.X / bw;
        var rawY = vs * translation.Y / bh;
        var appliedX = PanelState.ClampScale(g.ScaleX + rawX) - g.ScaleX;
        var appliedY = PanelState.ClampScale(g.ScaleY + rawY) - g.ScaleY;
        return (new Vector(rawX, rawY), new Vector(hs * appliedX * bw / 2, vs * appliedY * bh / 2));
    }
}

/// <summary>
/// Text body for a telemetry panel: the big value, its unit, an optional clock and detail
/// line, and an optional progress bar.
/// </summary>
sealed class PanelReadout : Grid
{
    private readonly TextBlock value = Theme.Text("", 36, Theme.InkBrush, FontWeights.Black, upper: false);
    private readonly TextBlock unit = Theme.Text("", 11, Theme.InkBrush, FontWeights.Bold);
    private readonly TextBlock clockLabel = Theme.Text("", 8, Theme.InkBrush, FontWeights.Bold);
    private readonly TextBlock clockValue = Theme.Text("", 20, Theme.InkBrush, FontWeights.Black, upper: false);
    private readonly StackPanel clock = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
    private readonly TextBlock detail = Theme.Text("", 9, Theme.InkMuted, FontWeights.Bold);
    private readonly Rectangle progress = new() { Height = 3, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom };
    private Color tint;

    public PanelReadout()
    {
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var row = new DockPanel { Margin = new Thickness(9, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center, LastChildFill = false };
        clockLabel.HorizontalAlignment = HorizontalAlignment.Right;
        clockValue.HorizontalAlignment = HorizontalAlignment.Right;
        clock.Children.Add(clockLabel);
        clock.Children.Add(clockValue);
        DockPanel.SetDock(clock, Dock.Right);
        row.Children.Add(clock);
        var headline = new StackPanel { Orientation = Orientation.Horizontal };
        unit.VerticalAlignment = VerticalAlignment.Bottom;
        unit.Margin = new Thickness(5, 0, 0, 8);
        headline.Children.Add(value);
        headline.Children.Add(unit);
        // Long values shrink to fit rather than clip.
        var fit = new Viewbox { Child = headline, StretchDirection = StretchDirection.DownOnly, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left };
        row.Children.Add(fit);
        Children.Add(row);
        detail.Margin = new Thickness(9, 0, 9, 7);
        SetRow(detail, 1);
        Children.Add(detail);
        SetRowSpan(progress, 2);
        Children.Add(progress);
        SizeChanged += (_, _) => UpdateProgressWidth();
    }

    private double fraction;

    public void Update(PanelContent content, Color tint)
    {
        if (this.tint != tint)
        {
            this.tint = tint;
            value.Effect = Theme.Phosphor(tint, 7);
            clockValue.Effect = Theme.Phosphor(tint, 5);
            unit.Foreground = Theme.Brush(tint);
            clockLabel.Foreground = Theme.Brush(tint);
            progress.Fill = Theme.Brush(tint);
        }
        value.Text = content.Value;
        unit.Text = content.Unit.ToUpperInvariant();
        unit.Visibility = content.Unit.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        clock.Visibility = content.Clock == null ? Visibility.Collapsed : Visibility.Visible;
        if (content.Clock != null)
        {
            clockLabel.Text = content.Clock.Label.ToUpperInvariant();
            clockValue.Text = content.Clock.Value;
        }
        detail.Text = content.Detail.ToUpperInvariant();
        detail.Visibility = content.Detail.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        progress.Visibility = content.Progress == null ? Visibility.Collapsed : Visibility.Visible;
        fraction = Math.Clamp(content.Progress ?? 0, 0, 1);
        UpdateProgressWidth();
    }

    private void UpdateProgressWidth() => progress.Width = Math.Max(0, ActualWidth * fraction);
}

/// <summary>A minimized field: still a live readout, just small. Clicking restores it while Customize is on.</summary>
sealed class MinimizedChip : Border
{
    public PanelId Id { get; }
    public PanelContent Content { get; }

    public MinimizedChip(PanelId id, PanelContent content, bool restorable, Action onRestore, Action? onRemove = null)
    {
        Id = id;
        Content = content;
        var tint = Theme.Brush(id.Tint());
        Background = Theme.Brush(Theme.Black, 0.72);
        BorderBrush = Theme.Brush(id.Tint(), 0.6);
        BorderThickness = new Thickness(2);
        Padding = new Thickness(8, 4, 8, 4);
        Margin = new Thickness(0, 0, 6, 0);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var glyph = Theme.Text(id.Glyph(), 9, tint, FontWeights.Black);
        row.Children.Add(glyph);
        var title = Theme.Text(content.Title, 9, tint, FontWeights.Black);
        title.Margin = new Thickness(5, 0, 5, 0);
        title.VerticalAlignment = VerticalAlignment.Center;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(title);
        var value = Theme.Text(content.Value, 12, Theme.InkBrush, FontWeights.Black, upper: false);
        value.Effect = Theme.Phosphor(id.Tint(), 5);
        row.Children.Add(value);
        if (content.Unit.Length > 0)
        {
            var unit = Theme.Text(content.Unit, 8, tint);
            unit.Margin = new Thickness(5, 0, 0, 0);
            unit.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(unit);
        }
        Child = row;
        if (!restorable) return;
        if (onRemove != null)
        {
            // While customizing, a ✕ on the chip removes the panel entirely.
            var remove = new Border
            {
                Background = tint,
                Margin = new Thickness(6, 0, 0, 0),
                Padding = new Thickness(3, 0, 3, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Remove (bring it back from Removed ▾)",
                Child = Theme.Text("✕", 9, Theme.Brush(Theme.PanelDark), FontWeights.Black),
            };
            remove.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                onRemove();
            };
            row.Children.Add(remove);
        }
        Cursor = Cursors.Hand;
        // Restores on release, not press: a press that moves is a drag (MainWindow moves the
        // chip), and the release then never reaches the chip.
        var pressed = false;
        MouseEnter += (_, _) => { BorderBrush = tint; glyph.Text = "▲"; };
        MouseLeave += (_, _) => { BorderBrush = Theme.Brush(id.Tint(), 0.6); glyph.Text = id.Glyph(); pressed = false; };
        MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            pressed = true;
        };
        MouseLeftButtonUp += (_, e) =>
        {
            if (!pressed) return;
            pressed = false;
            e.Handled = true;
            onRestore();
        };
    }
}
