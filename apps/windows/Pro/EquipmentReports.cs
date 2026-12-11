using System;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using uniffi.trainpane;

namespace Trainpane;

/// <summary>Help → Equipment reports…: the sharing setting and every report sent from this account.</summary>
sealed class EquipmentReportsWindow : Window
{
    private static EquipmentReportsWindow? open;

    public static void Show(Window owner, SensorStore sensors, AccountStore account)
    {
        if (open != null)
        {
            open.Activate();
            return;
        }
        open = new EquipmentReportsWindow(account) { Owner = owner };
        open.Closed += (_, _) => open = null;
        open.Show();
    }

    private readonly StackPanel list = new();

    private EquipmentReportsWindow(AccountStore account)
    {
        Title = "Equipment Reports";
        Icon = AppIcon.Image;
        Width = 580;
        Height = 540;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Theme.Brush(Theme.Void);

        var root = new DockPanel { Margin = new Thickness(20) };
        var top = new StackPanel();
        top.Children.Add(Theme.Text("EQUIPMENT REPORTS", 11, Theme.Brush(Theme.Cyan), FontWeights.Black));
        var about = Theme.Paragraph("When a workout ends, the push popover can send which devices it used, their make, model and firmware, how often they dropped and whether you marked them ✓ or ✕. They build the supported hardware list. No workout data is sent.");
        about.Margin = new Thickness(0, 10, 0, 10);
        top.Children.Add(about);
        var share = new CheckBox
        {
            Content = Theme.Text("Share equipment reports with TrainPane", 10, Theme.InkBrush, FontWeights.Bold, upper: false),
            IsChecked = Settings.GetBool(SensorStore.ShareEquipmentKey),
            Margin = new Thickness(0, 0, 0, 12),
        };
        share.Checked += (_, _) => Settings.Set(SensorStore.ShareEquipmentKey, true);
        share.Unchecked += (_, _) => Settings.Set(SensorStore.ShareEquipmentKey, false);
        top.Children.Add(share);
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        root.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
        Load(account);
    }

    private async void Load(AccountStore account)
    {
        if (account.State != AccountState.SignedIn)
        {
            list.Children.Add(Theme.Text("Sign in to see the reports sent from your account", 9, Theme.InkFaint));
            return;
        }
        list.Children.Add(Theme.Text("Loading…", 9, Theme.InkFaint));
        try
        {
            var reports = await account.EquipmentReports();
            list.Children.Clear();
            if (reports.Length == 0) list.Children.Add(Theme.Text("None sent yet", 9, Theme.InkFaint));
            foreach (var report in reports)
            {
                var created = Text(report, "createdAt");
                var heading = $"{(created.Length >= 10 ? created[..10] : created)} · {Text(report, "workoutKind").ToUpperInvariant()} · {(report.TryGetProperty("workoutSeconds", out var s) ? s.GetDouble() / 60 : 0):0} MIN · {Text(report, "appVersion")} · {Text(report, "os")}";
                var head = Theme.Text(heading, 9, Theme.InkFaint, FontWeights.Black);
                head.Margin = new Thickness(0, 8, 0, 2);
                list.Children.Add(head);
                foreach (var device in report.GetProperty("devices").EnumerateArray())
                {
                    var line = Theme.Text(Line(device), 10, Theme.InkBrush, FontWeights.Bold, upper: false);
                    line.TextWrapping = TextWrapping.Wrap;
                    line.TextTrimming = TextTrimming.None;
                    list.Children.Add(line);
                }
            }
        }
        catch (Exception error)
        {
            list.Children.Clear();
            list.Children.Add(Theme.Text(error.Message, 9, Theme.InkFaint));
        }
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static string Line(JsonElement device)
    {
        var verdict = device.TryGetProperty("worked", out var worked) && worked.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? (worked.GetBoolean() ? "✓" : "✕") : "–";
        var parts = new[] { Text(device, "name"), Text(device, "manufacturer"), Text(device, "firmware") is { Length: > 0 } fw ? $"fw {fw}" : "" }
            .Where(p => p.Length > 0).ToList();
        if (device.TryGetProperty("roles", out var roles)) parts.Add(string.Join(", ", roles.EnumerateArray().Select(r => r.GetString())));
        if (device.TryGetProperty("drops", out var drops) && drops.GetDouble() > 0) parts.Add($"{drops.GetDouble():0} drop{(drops.GetDouble() == 1 ? "" : "s")}");
        if (Text(device, "note") is { Length: > 0 } note) parts.Add($"“{note}”");
        return $"{verdict} {string.Join(" · ", parts)}";
    }
}
