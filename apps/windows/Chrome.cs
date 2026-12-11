using System;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Trainpane;

/// <summary>
/// An arcade key: a recessed dark key, or a lit, filled one when it has a tint. Hovering
/// presses it into its own shadow — the whole 3D-bevel trick of the era.
/// </summary>
sealed class ChromeButton : Grid
{
    public event Action? Click;

    private readonly Border shadow = new() { Background = Theme.Brush(Theme.Black, 0.65) };
    private readonly Border face = new() { BorderThickness = new Thickness(2), Padding = new Thickness(11, 5, 11, 5) };
    private readonly TextBlock glyphText = Theme.Text("", 10, Theme.InkMuted, FontWeights.Black);
    private readonly TextBlock titleText = Theme.Text("", 11, Theme.InkMuted, FontWeights.Black);
    private readonly TextBlock hintText = Theme.Text("", 9, Theme.InkMuted, FontWeights.Bold);
    private Color? tint;
    private bool hovering;
    private bool pressed;

    public ChromeButton(string title, string? glyph = null, Color? tint = null, string? hint = null, Action? click = null)
    {
        Cursor = Cursors.Hand;
        Focusable = false;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Center;
        SnapsToDevicePixels = true;
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        glyphText.Margin = new Thickness(0, 0, 5, 0);
        hintText.Margin = new Thickness(5, 0, 0, 0);
        hintText.Opacity = 0.6;
        hintText.VerticalAlignment = VerticalAlignment.Center;
        glyphText.VerticalAlignment = VerticalAlignment.Center;
        titleText.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(glyphText);
        row.Children.Add(titleText);
        row.Children.Add(hintText);
        face.Child = row;
        Children.Add(shadow);
        Children.Add(face);
        Title = title;
        Glyph = glyph;
        Hint = hint;
        this.tint = tint;
        if (click != null) Click += click;
        MouseEnter += (_, _) => { hovering = true; Refresh(); };
        MouseLeave += (_, _) => { hovering = false; pressed = false; Refresh(); };
        MouseLeftButtonDown += (_, e) => { pressed = true; e.Handled = true; };
        MouseLeftButtonUp += (_, e) =>
        {
            if (!pressed || !IsEnabled) return;
            pressed = false;
            e.Handled = true;
            Click?.Invoke();
        };
        IsEnabledChanged += (_, _) => Opacity = IsEnabled ? 1 : 0.4;
        Refresh();
    }

    public string Title
    {
        set => titleText.Text = value.ToUpperInvariant();
    }

    public string? Glyph
    {
        set
        {
            glyphText.Text = value ?? "";
            glyphText.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    public string? Hint
    {
        set
        {
            hintText.Text = value ?? "";
            hintText.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    public Color? Tint
    {
        get => tint;
        set { tint = value; Refresh(); }
    }

    private void Refresh()
    {
        var offset = hovering ? 2 : 0;
        var depth = hovering ? 2 : 4;
        face.Margin = new Thickness(offset, offset, 4 - offset, 4 - offset);
        shadow.Margin = new Thickness(depth, depth, 0, 0);
        Brush text;
        if (tint is Color lit)
        {
            face.Background = Theme.Brush(lit, hovering ? 1 : 0.85);
            face.BorderBrush = Theme.Brush(Theme.Ink, 0.85);
            text = Theme.Brush(Theme.PanelDark);
        }
        else
        {
            face.Background = Theme.Brush(hovering ? Theme.Panel : Theme.PanelDark);
            face.BorderBrush = hovering ? Theme.Brush(Theme.Cyan) : Theme.Brush(Theme.Ink, 0.30);
            text = hovering ? Theme.InkBrush : Theme.InkMuted;
        }
        glyphText.Foreground = text;
        titleText.Foreground = text;
        hintText.Foreground = text;
    }
}

/// <summary>How a listed peripheral relates to this app.</summary>
enum DeviceLink
{
    /// <summary>Advertising, nothing holds it here.</summary>
    Available,
    /// <summary>Windows already has a link to it, for another app or from pairing.</summary>
    HeldByOther,
    /// <summary>This app owns the link, so the row disconnects.</summary>
    Mine,
}

static class DeviceLinkStyle
{
    public static Color Accent(this DeviceLink link) => link switch
    {
        DeviceLink.Available => Theme.Lime,
        DeviceLink.HeldByOther => Theme.Amber,
        _ => Theme.Cyan,
    };

    public static string Glyph(this DeviceLink link) => link switch
    {
        DeviceLink.Available => "·",
        DeviceLink.HeldByOther => "◈",
        _ => "◆",
    };

    public static string Label(this DeviceLink link) => link switch
    {
        DeviceLink.Available => "[ CONNECT ]",
        DeviceLink.HeldByOther => "[ IN USE · CONNECT ]",
        _ => "[ DISCONNECT ]",
    };
}

/// <summary>One row of the device list: clicking connects, or disconnects a link of ours.</summary>
sealed class DeviceRow : Border
{
    /// <param name="detail">Maker and firmware, once the device has said.</param>
    public DeviceRow(string name, DeviceLink link, Action action, string? detail = null)
    {
        var accent = link.Accent();
        Cursor = Cursors.Hand;
        BorderThickness = new Thickness(2);
        Padding = new Thickness(9, 6, 9, 6);
        Margin = new Thickness(0, 0, 0, 4);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var glyph = Theme.Text(link.Glyph(), 11, Theme.Brush(accent), FontWeights.Black);
        glyph.Margin = new Thickness(0, 0, 8, 0);
        var titleText = Theme.Text(name, 11, Theme.InkBrush, FontWeights.Bold);
        var title = new StackPanel();
        title.Children.Add(titleText);
        if (!string.IsNullOrEmpty(detail)) title.Children.Add(Theme.Text(detail, 8, Theme.InkFaint, FontWeights.Bold));
        var label = Theme.Text(link.Label(), 9, Theme.InkFaint, FontWeights.Black);
        label.Margin = new Thickness(8, 0, 0, 0);
        label.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(title, 1);
        Grid.SetColumn(label, 2);
        grid.Children.Add(glyph);
        grid.Children.Add(title);
        grid.Children.Add(label);
        Child = grid;

        void Paint(bool hovering)
        {
            Background = hovering ? Theme.Brush(Theme.Panel) : Theme.Brush(Theme.Black, 0.35);
            BorderBrush = hovering ? Theme.Brush(accent) : link == DeviceLink.Available ? Theme.Brush(Theme.Ink, 0.18) : Theme.Brush(accent, 0.45);
            glyph.Text = hovering ? (link == DeviceLink.Mine ? "✕" : "▶") : link.Glyph();
            label.Foreground = hovering ? Theme.Brush(accent) : link == DeviceLink.Available ? Theme.InkFaint : Theme.Brush(accent, 0.75);
        }
        Paint(false);
        MouseEnter += (_, _) => Paint(true);
        MouseLeave += (_, _) => Paint(false);
        MouseLeftButtonUp += (_, e) => { e.Handled = true; action(); };
    }
}

/// <summary>
/// Strava's own "Connect with Strava" button, unmodified, as its brand guidelines ask: the
/// orange file from developers.strava.com (Assets/ConnectWithStrava.png, the 2x one, drawn at
/// 237 × 48). It starts the same connect flow, which ends on strava.com/oauth/authorize.
/// </summary>
sealed class ConnectWithStravaButton : Border
{
    private static ImageSource? image;

    public ConnectWithStravaButton(Action click)
    {
        HorizontalAlignment = HorizontalAlignment.Left;
        Cursor = Cursors.Hand;
        ToolTip = "Connect with Strava";
        System.Windows.Automation.AutomationProperties.SetName(this, "Connect with Strava");
        if (LoadImage() is ImageSource source)
        {
            var picture = new Image { Source = source, Width = 237, Height = 48, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
            Child = picture;
        }
        else
        {
            // Only if the exe lost the file: still say what it does.
            Child = new ChromeButton("Connect with Strava", "⇪", Theme.StravaOrange);
        }
        MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            click();
        };
    }

    private static ImageSource? LoadImage()
    {
        if (image != null) return image;
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("ConnectWithStrava.png");
        if (stream == null) return null;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return image = bitmap;
    }
}
