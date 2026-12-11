using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Trainpane;

/// <summary>Alerts in the app's own style: a question, its explanation and a row of keys.</summary>
static class Dialogs
{
    /// <summary>
    /// Asks and waits. Returns the index of the key pressed, or -1 when the window was closed
    /// some other way. With <paramref name="notePlaceholder"/>, a one-line text field is shown and returned in <paramref name="note"/>.
    /// Keys past the end of <paramref name="tints"/> are plain.
    /// </summary>
    public static int Ask(Window? owner, string title, string message, string[] buttons, Color[]? tints = null,
        string? notePlaceholder = null, Color? accent = null)
    {
        return Ask(owner, title, message, buttons, out _, tints, notePlaceholder, accent);
    }

    public static int Ask(Window? owner, string title, string message, string[] buttons, out string note, Color[]? tints = null,
        string? notePlaceholder = null, Color? accent = null)
    {
        var result = -1;
        var window = new Window
        {
            Title = "TrainPane",
            Owner = owner is { IsVisible: true } ? owner : null,
            WindowStartupLocation = owner is { IsVisible: true } ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            SizeToContent = SizeToContent.Height,
            Width = 460,
            ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Theme.Void),
            ShowInTaskbar = owner == null,
            Topmost = owner?.Topmost ?? false,
        };
        var stack = new StackPanel { Margin = new Thickness(20) };
        var heading = new TextBlock
        {
            Text = title,
            FontFamily = Theme.Body,
            FontSize = 17,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(accent ?? Theme.Ink),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        };
        stack.Children.Add(heading);
        stack.Children.Add(Theme.Paragraph(message));
        TextBox? field = null;
        if (notePlaceholder != null)
        {
            field = Forms.Field(notePlaceholder);
            field.Margin = new Thickness(0, 12, 0, 0);
            stack.Children.Add(field);
        }
        var row = new WrapPanel { Margin = new Thickness(0, 18, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
        for (var index = 0; index < buttons.Length; index++)
        {
            var chosen = index;
            var key = new ChromeButton(buttons[index], tint: tints != null && index < tints.Length ? tints[index] : null)
            {
                Margin = new Thickness(8, 0, 0, 0),
            };
            key.Click += () =>
            {
                result = chosen;
                window.Close();
            };
            row.Children.Add(key);
        }
        stack.Children.Add(row);
        window.Content = stack;
        window.Loaded += (_, _) => field?.Focus();
        window.ShowDialog();
        note = field?.Text ?? "";
        return result;
    }

    public static void Tell(Window? owner, string title, string message) => Ask(owner, title, message, new[] { "OK" });
}

/// <summary>Plain text fields in the app's style.</summary>
static class Forms
{
    public static TextBox Field(string placeholder, string text = "", double size = 11)
    {
        var field = new TextBox
        {
            Text = text,
            FontFamily = Theme.Pixel,
            FontSize = size,
            FontWeight = FontWeights.Bold,
            Foreground = Theme.InkBrush,
            CaretBrush = Theme.InkBrush,
            Background = Theme.Brush(Theme.PanelDark),
            BorderBrush = Theme.Brush(Theme.Ink, 0.25),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 4, 6, 4),
            SelectionBrush = Theme.Brush(Theme.Cyan),
            ToolTip = placeholder,
        };
        // A placeholder drawn behind the text while the field is empty: a wide dark strip
        // with the hint at its left, clipped to the field.
        var empty = new VisualBrush(new Border
        {
            Width = 3000,
            Height = 80,
            Background = Theme.Brush(Theme.PanelDark),
            Child = new TextBlock
            {
                Text = placeholder,
                FontFamily = Theme.Pixel,
                FontSize = size,
                Foreground = Theme.InkFaint,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            },
        })
        {
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Center,
            Stretch = Stretch.None,
        };
        void Paint() => field.Background = field.Text.Length == 0 ? empty : Theme.Brush(Theme.PanelDark);
        field.TextChanged += (_, _) => Paint();
        Paint();
        return field;
    }
}
