using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Trainpane;

/// <summary>
/// First-run setup: what TrainPane is, the safety warning (which has to be accepted before
/// anything else), Bluetooth and pairing, the TrainPane account and Strava, and units.
/// Shown as a dialog until finished; Help ▾ → Setup &amp; Safety… shows it again.
/// </summary>
sealed class Onboarding : Window
{
    /// <summary>Raise this when the safety text changes materially, so everyone sees it again.</summary>
    public const int Version = 1;
    public const string CompletedKey = "onboardingVersion";

#if PRO
    private enum Step { Welcome, Safety, Devices, Account, Units }
    private static readonly string[] Titles = { "WELCOME", "SAFETY", "DEVICES", "STRAVA", "UNITS" };
#else
    private enum Step { Welcome, Safety, Devices, Units }
    private static readonly string[] Titles = { "WELCOME", "SAFETY", "DEVICES", "UNITS" };
#endif

    private readonly SensorStore sensors;
#if PRO
    private readonly AccountStore account;
#endif
    private readonly Func<bool> km;
    private readonly Action<bool> setKm;
    private readonly StackPanel progress = new() { Orientation = Orientation.Horizontal };
    private readonly ContentControl body = new();
    private readonly DockPanel footer = new() { LastChildFill = false };
    private Step step = Step.Welcome;
    private bool safetyAccepted;

#if PRO
    public static void Show(Window owner, SensorStore sensors, AccountStore account, Func<bool> km, Action<bool> setKm)
    {
        var window = new Onboarding(sensors, account, km, setKm) { Owner = owner.IsVisible ? owner : null };
        window.ShowDialog();
    }

    private Onboarding(SensorStore sensors, AccountStore account, Func<bool> km, Action<bool> setKm)
    {
        this.account = account;
#else
    public static void Show(Window owner, SensorStore sensors, Func<bool> km, Action<bool> setKm)
    {
        var window = new Onboarding(sensors, km, setKm) { Owner = owner.IsVisible ? owner : null };
        window.ShowDialog();
    }

    private Onboarding(SensorStore sensors, Func<bool> km, Action<bool> setKm)
    {
#endif
        this.sensors = sensors;
        this.km = km;
        this.setKm = setKm;
        Title = "TrainPane Setup";
        Icon = AppIcon.Image;
        Width = 600;
        Height = 560;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Theme.Brush(Theme.Void);
        ShowInTaskbar = false;

        var root = new DockPanel { Margin = new Thickness(22) };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        header.Children.Add(Theme.Text("TrainPane setup", 11, Theme.Brush(Theme.Lime), FontWeights.Black));
        progress.HorizontalAlignment = HorizontalAlignment.Right;
        header.Children.Add(progress);
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        footer.Margin = new Thickness(0, 16, 0, 0);
        root.Children.Add(header);
        root.Children.Add(footer);
        root.Children.Add(body);
        Content = root;

        sensors.Changed += Rebuild;
#if PRO
        account.Changed += Rebuild;
#endif
        Closed += (_, _) =>
        {
            sensors.Changed -= Rebuild;
#if PRO
            account.Changed -= Rebuild;
#endif
        };
        // Closing the window early still counts as seen once the safety notice is accepted;
        // before that, it comes back at the next launch.
        Closing += (_, _) =>
        {
            if (safetyAccepted) Settings.Set(CompletedKey, Version);
#if PRO
            Usage.Onboarding(Titles[(int)step].ToLowerInvariant(), finished);
#endif
        };
        Rebuild();
    }

    private void Rebuild()
    {
        progress.Children.Clear();
        for (var index = 0; index < Titles.Length; index++)
        {
            var current = index == (int)step;
            var label = Theme.Text(Titles[index], 9, current ? Theme.Brush(Theme.PanelDark) : index < (int)step ? Theme.InkBrush : Theme.InkFaint);
            progress.Children.Add(new Border
            {
                Child = label,
                Padding = new Thickness(6, 3, 6, 3),
                Margin = new Thickness(6, 0, 0, 0),
                Background = current ? Theme.Brush(Theme.Lime) : Brushes.Transparent,
            });
        }
        body.Content = step switch
        {
            Step.Welcome => Welcome(),
            Step.Safety => Safety(),
            Step.Devices => Devices(),
#if PRO
            Step.Account => AccountStep(),
#endif
            _ => Units(),
        };
        BuildFooter();
    }

    private static UIElement Welcome() => Stack(
        Heading("Only the numbers you want, right where you want them"),
        Para("TrainPane reads your trainer, treadmill and heart-rate strap over Bluetooth and shows live power, pace and heart rate in panels you can arrange. Overlay mode (Ctrl+T) makes the window see-through, so the panels float over a show, a video or your work."),
        Para("It can run structured workouts in ERG mode, and when a workout ends it asks whether to push it to Strava or trash it."),
        Para("This takes about a minute. You can skip the optional steps and come back with Help ▾ → Setup & Safety…."));

    private UIElement Safety()
    {
        var check = new CheckBox
        {
            IsChecked = safetyAccepted,
            Margin = new Thickness(0, 8, 0, 0),
            Content = new TextBlock
            {
                Text = "I understand, and I use TrainPane with my equipment at my own risk.",
                FontFamily = Theme.Body,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.InkBrush,
                TextWrapping = TextWrapping.Wrap,
            },
        };
        check.Checked += (_, _) => { safetyAccepted = true; BuildFooter(); };
        check.Unchecked += (_, _) => { safetyAccepted = false; BuildFooter(); };
        var links = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        links.Children.Add(Link("Terms of service", "https://trainpane.com/terms/"));
        links.Children.Add(Link("Privacy policy", "https://trainpane.com/privacy/"));
        return Stack(
            Heading("Before you train"),
            Bullet("In ERG mode, TrainPane sets your bike trainer's resistance, which can rise quickly at the start of an interval. It never controls a treadmill: it only reads its speed and incline."),
            Bullet("Stay alert and in control. Use your equipment's safety features, such as a treadmill's safety key, and know how to stop it quickly."),
            Bullet("Bluetooth and software can fail. Never rely on TrainPane to stop or slow your equipment."),
            Bullet("Check with a doctor before starting a training program. Stop at once if you feel faint, dizzy, short of breath or in pain."),
            Bullet("The numbers come from your sensors and may be inaccurate. Don't use them for medical decisions."),
            links,
            check);
    }

    private UIElement Devices()
    {
        var unavailable = sensors.Status.ToLowerInvariant().Contains("unavailable") || sensors.Status.ToLowerInvariant().Contains("off");
        var status = new DockPanel();
        var light = new Border
        {
            Width = 8,
            Height = 8,
            Background = Theme.Brush(unavailable ? Theme.Red : Theme.Lime),
            Effect = Theme.Phosphor(unavailable ? Theme.Red : Theme.Lime, 5),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        status.Children.Add(light);
        var action = unavailable
            ? new ChromeButton("Bluetooth settings", "⚙", Theme.Amber, click: () => Shell.Open("ms-settings:bluetooth"))
            : new ChromeButton("Scan", "◎", Theme.Cyan, click: sensors.Scan);
        DockPanel.SetDock(action, Dock.Right);
        status.Children.Add(action);
        var summary = Theme.Text(sensors.Status, 10, Theme.InkBrush);
        summary.VerticalAlignment = VerticalAlignment.Center;
        summary.TextWrapping = TextWrapping.Wrap;
        status.Children.Add(summary);

        var showAll = Settings.GetBool(SensorStore.ShowAllKey);
        var filter = new StackPanel { Orientation = Orientation.Horizontal };
        filter.Children.Add(new ChromeButton(showAll ? "All devices · On" : "All devices", "◇", showAll ? Theme.Violet : null, click: () =>
        {
            Settings.Set(SensorStore.ShowAllKey, !showAll);
            sensors.Scan();
            Rebuild();
        }));
        var filterNote = Theme.Text(showAll ? "Showing every named Bluetooth device" : "Not listed? Show all devices", 8, Theme.InkFaint);
        filterNote.VerticalAlignment = VerticalAlignment.Center;
        filterNote.Margin = new Thickness(10, 0, 0, 0);
        filter.Children.Add(filterNote);

        return Stack(
            Heading("Bluetooth and your devices"),
            status,
            Para("Wake your trainer or treadmill and put on your heart-rate strap, then click a device to connect. Close Zwift and other training apps first: many devices take one connection at a time. You can pair more later from the Devices key."),
            filter,
            MainWindow.DeviceList(sensors, null, 150));
    }

#if PRO
    private UIElement AccountStep()
    {
        var signedIn = account.State == AccountState.SignedIn;
        var rows = new StackPanel();
        rows.Children.Add(CheckRow("TrainPane account", signedIn,
            signedIn ? (account.Email.Length == 0 ? "signed in" : account.Email) : null,
            account.State == AccountState.SignedOut ? new ChromeButton("Sign in", "⎆", Theme.Lime, click: account.SignIn) : null));
        rows.Children.Add(CheckRow("Strava", account.StravaConnected,
            account.StravaConnected ? account.User?.Strava.AthleteName ?? "connected" : null,
            !signedIn || account.StravaConnected ? null
                : account.StravaWaitlisted ? (UIElement)Theme.Text("On the Strava waitlist", 9, Theme.InkMuted)
                : account.StravaFull ? (UIElement)new ChromeButton("Join Strava waitlist", "⧗", Theme.Orange, click: account.JoinStravaWaitlist)
                : new ConnectWithStravaButton(account.ConnectStrava)));
        var box = Theme.PixelBox(rows, Theme.Black.Opacity(0.45), Theme.Lime, padding: new Thickness(12));
        var stack = Stack(
            Heading("Push workouts to Strava"),
            Para("Sign in to your TrainPane account with email or Google (free; after 30 days it asks whether you'd like to support it for $1.99 a month), then connect Strava. When a workout ends, TrainPane asks whether to push it or trash it. Optional: you can also save a TCX file from any workout and upload it yourself."),
            box);
        if (account.State == AccountState.NotConfigured)
        {
            stack.Children.Add(Theme.Text("Accounts aren't set up in this build", 9, Theme.InkMuted));
        }
        if (account.Status.Length > 0)
        {
            var status = Theme.Text((account.Busy ? "… " : "") + account.Status, 9, Theme.InkMuted);
            status.TextWrapping = TextWrapping.Wrap;
            stack.Children.Add(status);
        }
        stack.Children.Add(Theme.Text("Compatible with Strava", 8, Theme.InkFaint));
        return stack;
    }
#endif

    private UIElement Units()
    {
        var useKm = km();
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new ChromeButton("Miles", useKm ? "○" : "●", useKm ? null : Theme.Lime, click: () => { setKm(false); Rebuild(); }));
        var kilometers = new ChromeButton("Kilometers", useKm ? "●" : "○", useKm ? Theme.Lime : null, click: () => { setKm(true); Rebuild(); })
        {
            Margin = new Thickness(10, 0, 0, 0),
        };
        row.Children.Add(kilometers);
        var last = Para("That's it. Start a workout from the Workout key, and press Ctrl+T for overlay mode.");
        last.Margin = new Thickness(0, 8, 0, 0);
        var stack = Stack(
            Heading("Miles or kilometers?"),
            Para("Used for distance and pace. You can switch any time with the MI/KM switch on the distance panel."),
            row);
#if PRO
        var share = new CheckBox
        {
            Content = Theme.Text("Share usage data to help improve TrainPane", 10, Theme.InkBrush, FontWeights.Bold, upper: false),
            IsChecked = Usage.Enabled,
            Margin = new Thickness(0, 12, 0, 4),
        };
        share.Checked += (_, _) => Usage.SetEnabled(true);
        share.Unchecked += (_, _) => Usage.SetEnabled(false);
        stack.Children.Add(share);
        stack.Children.Add(Para("Off unless you tick it. Counts like the app version, which panels and features get used and how workouts end, under a random ID that isn't your account. Never workout data. Help → Share usage data turns it off again."));
#endif
        stack.Children.Add(last);
        return stack;
    }

    private void BuildFooter()
    {
        footer.Children.Clear();
        if (step != Step.Welcome) footer.Children.Add(new ChromeButton("Back", "◁", click: () => Move(-1)));
        ChromeButton next = step switch
        {
            Step.Welcome => new ChromeButton("Get started", "▷", Theme.Lime, click: () => Move(1)),
            Step.Safety => new ChromeButton("I understand", "✓", safetyAccepted ? Theme.Lime : null, click: () =>
            {
                if (!safetyAccepted) return;
                SessionLog.Shared.Info("app", $"Safety notice accepted (v{Version})");
                Move(1);
            })
            { Opacity = safetyAccepted ? 1 : 0.5 },
#if PRO
            Step.Account => IsStepDone
                ? new ChromeButton("Next", "▷", Theme.Lime, click: () => Move(1))
                : new ChromeButton("Skip for now", "▷", click: () => Move(1)),
#endif
            Step.Devices => IsStepDone
                ? new ChromeButton("Next", "▷", Theme.Lime, click: () => Move(1))
                : new ChromeButton("Skip for now", "▷", click: () => Move(1)),
            _ => new ChromeButton("Start training", "▶", Theme.Lime, click: Finish),
        };
        DockPanel.SetDock(next, Dock.Right);
        footer.Children.Add(next);
    }

    private bool IsStepDone => step switch
    {
        Step.Devices => sensors.ConnectedIds.Count > 0,
#if PRO
        Step.Account => account.StravaConnected,
#endif
        _ => true,
    };

    private void Move(int delta)
    {
        var next = (int)step + delta;
        if (next < 0 || next > (int)Step.Units) return;
        // The safety step can't be passed without accepting it.
        if (delta > 0 && step == Step.Safety && !safetyAccepted) return;
        step = (Step)next;
        Rebuild();
    }

#if PRO
    private bool finished;
#endif

    private void Finish()
    {
#if PRO
        finished = true;
#endif
        Settings.Set(CompletedKey, Version);
        Close();
    }

    // Pieces

    private static StackPanel Stack(params UIElement[] children)
    {
        var stack = new StackPanel();
        foreach (var child in children)
        {
            if (child is FrameworkElement element && element.Margin == default) element.Margin = new Thickness(0, 0, 0, 12);
            stack.Children.Add(child);
        }
        return stack;
    }

    private static TextBlock Heading(string text) => new()
    {
        Text = text,
        FontFamily = Theme.Body,
        FontSize = 20,
        FontWeight = FontWeights.Bold,
        Foreground = Theme.InkBrush,
        TextWrapping = TextWrapping.Wrap,
    };

    private static TextBlock Para(string text) => Theme.Paragraph(text);

    private static UIElement Bullet(string text)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var mark = Theme.Text("▸", 10, Theme.Brush(Theme.Amber), FontWeights.Black);
        mark.Margin = new Thickness(0, 3, 8, 0);
        mark.VerticalAlignment = VerticalAlignment.Top;
        row.Children.Add(mark);
        row.Children.Add(Para(text));
        return row;
    }

    private static TextBlock Link(string title, string url)
    {
        var link = new Hyperlink(new Run(title.ToUpperInvariant())) { Foreground = Theme.Brush(Theme.Cyan) };
        link.Click += (_, _) => Shell.Open(url);
        return new TextBlock(link)
        {
            FontFamily = Theme.Pixel,
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 14, 0),
        };
    }

    private static UIElement CheckRow(string title, bool done, string? detail, UIElement? action)
    {
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
        var mark = Theme.Text(done ? "✓" : "○", 12, done ? Theme.Brush(Theme.Lime) : Theme.InkFaint, FontWeights.Black);
        mark.Margin = new Thickness(0, 0, 10, 0);
        mark.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(mark);
        if (action != null)
        {
            DockPanel.SetDock(action, Dock.Right);
            row.Children.Add(action);
        }
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Theme.Text(title, 10, Theme.InkBrush));
        if (detail != null) text.Children.Add(Theme.Paragraph(detail, 12));
        row.Children.Add(text);
        return row;
    }
}
