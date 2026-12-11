using System;
using System.Windows;
using System.Windows.Controls;
using uniffi.trainpane;

namespace Trainpane;

/// <summary>
/// The dialog a ramp test opens once the rider stops pedalling (RampTestWatch): the FTP it
/// came to, and the choice to end the workout there or ride on. Styled like the setup dialog.
/// </summary>
sealed class FtpResult : Window
{
    private bool stopping;

    /// <summary>Shows the dialog; true when the rider chose to stop the workout.</summary>
    public static bool Show(Window owner, FtpEstimate ftp)
    {
        var window = new FtpResult(ftp) { Owner = owner.IsVisible ? owner : null };
        window.ShowDialog();
        return window.stopping;
    }

    private FtpResult(FtpEstimate ftp)
    {
        Title = "Ramp test complete";
        Icon = AppIcon.Image;
        Width = 480;
        Height = 380;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Theme.Brush(Theme.Void);
        ShowInTaskbar = false;

        var root = new DockPanel { Margin = new Thickness(22) };
        var header = Theme.Text("Ramp test complete", 11, Theme.Brush(Theme.Lime), FontWeights.Black);
        header.Margin = new Thickness(0, 0, 0, 16);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var footer = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 16, 0, 0) };
        footer.Children.Add(new ChromeButton("Keep riding", "▷", click: Close));
        var stop = new ChromeButton("Stop workout", "■", Theme.Lime, click: () => { stopping = true; Close(); });
        DockPanel.SetDock(stop, Dock.Right);
        footer.Children.Add(stop);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = "Your FTP",
            FontFamily = Theme.Body,
            FontSize = 20,
            FontWeight = FontWeights.Bold,
            Foreground = Theme.InkBrush,
            Margin = new Thickness(0, 0, 0, 8),
        });
        var value = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        var watts = Theme.Text(ftp.FtpWatts.ToString(), 56, Theme.Brush(Theme.Lime), FontWeights.Black);
        watts.Effect = Theme.Phosphor(Theme.Lime, 8);
        var unit = Theme.Text("W", 18, Theme.InkMuted, FontWeights.Bold);
        unit.VerticalAlignment = VerticalAlignment.Bottom;
        unit.Margin = new Thickness(8, 0, 0, 12);
        value.Children.Add(watts);
        value.Children.Add(unit);
        body.Children.Add(value);
        var why = Theme.Paragraph($"75% of your best minute, {Math.Round(ftp.BestWatts)} W. It stays in the FTP panel until you quit TrainPane.");
        why.Margin = new Thickness(0, 0, 0, 12);
        body.Children.Add(why);
        body.Children.Add(Theme.Paragraph("Stop the workout to push it or trash it. If you keep riding, the result updates when you stop."));
        root.Children.Add(body);
        Content = root;
    }
}
