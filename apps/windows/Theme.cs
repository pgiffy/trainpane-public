using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Trainpane;

/// <summary>
/// Synthwave CRT palette, the same as the macOS app's Theme: everything sits on near-black
/// with saturated phosphor accents, in a bitmap-era monospaced face.
/// </summary>
static class Theme
{
    public static Color Hex(uint hex) => Color.FromRgb((byte)(hex >> 16), (byte)(hex >> 8), (byte)hex);

    public static readonly Color Void = Hex(0x08041A);
    public static readonly Color Deep = Hex(0x14082E);
    public static readonly Color Panel = Hex(0x1B0B3B);
    public static readonly Color PanelDark = Hex(0x0E0524);
    public static readonly Color Magenta = Hex(0xFF2E88);
    public static readonly Color Cyan = Hex(0x25E5FF);
    public static readonly Color Lime = Hex(0x7CFF3B);
    public static readonly Color Amber = Hex(0xFFC42E);
    public static readonly Color Violet = Hex(0xB06CFF);
    public static readonly Color Ink = Hex(0xF3EBFF);
    public static readonly Color Red = Hex(0xFF4B4B);
    public static readonly Color Orange = Hex(0xFF8A3D);
    /// <summary>Strava's own orange, which its brand guidelines ask for on "View on Strava" links.</summary>
    public static readonly Color StravaOrange = Hex(0xFC5200);
    public static readonly Color Black = Colors.Black;

    public static Color Opacity(this Color color, double opacity) =>
        Color.FromArgb((byte)System.Math.Round(System.Math.Clamp(opacity, 0, 1) * 255), color.R, color.G, color.B);

    public static SolidColorBrush Brush(Color color, double opacity = 1)
    {
        var brush = new SolidColorBrush(color.Opacity(opacity * color.A / 255.0));
        brush.Freeze();
        return brush;
    }

    public static readonly Brush InkBrush = Brush(Ink);
    public static readonly Brush InkMuted = Brush(Ink, 0.62);
    public static readonly Brush InkFaint = Brush(Ink, 0.36);

    /// <summary>Bitmap-era type: the system monospaced faces are the closest built-in match.</summary>
    public static readonly FontFamily Pixel = new("Cascadia Mono, Consolas, Courier New");
    public static readonly FontFamily Body = new("Segoe UI");

    public static TextBlock Text(string text, double size, Brush foreground, FontWeight? weight = null, bool upper = true)
    {
        return new TextBlock
        {
            Text = upper ? text.ToUpperInvariant() : text,
            FontFamily = Pixel,
            FontSize = size,
            FontWeight = weight ?? FontWeights.Bold,
            Foreground = foreground,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
    }

    public static TextBlock Paragraph(string text, double size = 13, Brush? foreground = null)
    {
        return new TextBlock
        {
            Text = text,
            FontFamily = Body,
            FontSize = size,
            Foreground = foreground ?? InkMuted,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = size * 1.4,
        };
    }

    /// <summary>Phosphor bloom around glyphs.</summary>
    public static Effect Phosphor(Color color, double radius = 6) =>
        new DropShadowEffect { Color = color, BlurRadius = radius * 2, ShadowDepth = 0, Opacity = 0.75 };

    /// <summary>A box with a hard offset shadow (pixels do not feather) and a border.</summary>
    public static Grid PixelBox(UIElement content, Color fill, Color border, double borderWidth = 2, double shadowOffset = 4, Thickness? padding = null)
    {
        var grid = new Grid();
        grid.Children.Add(new Border
        {
            Background = Brush(Black, 0.65),
            Margin = new Thickness(shadowOffset, shadowOffset, 0, 0),
        });
        grid.Children.Add(new Border
        {
            Background = Brush(fill),
            BorderBrush = Brush(border),
            BorderThickness = new Thickness(borderWidth),
            Margin = new Thickness(0, 0, shadowOffset, shadowOffset),
            Padding = padding ?? new Thickness(10),
            Child = content,
        });
        return grid;
    }

    /// <summary>Single-pixel graph-paper lattice, as a tiled brush.</summary>
    public static Brush Grid(double step, Color color)
    {
        var group = new GeometryGroup();
        group.Children.Add(new RectangleGeometry(new Rect(0, 0, 1, step)));
        group.Children.Add(new RectangleGeometry(new Rect(0, 0, step, 1)));
        var brush = new DrawingBrush(new GeometryDrawing(Brush(color), null, group))
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, step, step),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, step, step),
            ViewboxUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None,
        };
        brush.Freeze();
        return brush;
    }

    /// <summary>Horizontal CRT raster lines, as a tiled brush.</summary>
    public static Brush Scanlines(double spacing = 3, double opacity = 0.20)
    {
        var brush = new DrawingBrush(new GeometryDrawing(Brush(Black, opacity), null, new RectangleGeometry(new Rect(0, 0, 1, 1))))
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 1, spacing),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, 1, spacing),
            ViewboxUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None,
        };
        brush.Freeze();
        return brush;
    }

    /// <summary>The mandatory 1984 backdrop: neon lattice behind raster lines.</summary>
    public static UIElement CrtBackground()
    {
        var grid = new Grid { IsHitTestVisible = false };
        grid.Children.Add(new Border { Background = new LinearGradientBrush(Deep, Void, 90) });
        grid.Children.Add(new Border { Background = Grid(24, Magenta.Opacity(0.12)) });
        grid.Children.Add(new Border { Background = Scanlines(4, 0.16) });
        return grid;
    }

    /// <summary>Unscaled telemetry panel footprint.</summary>
    public static readonly Size PanelSize = new(216, 104);
}
