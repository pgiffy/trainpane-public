using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using Microsoft.Win32;
using uniffi.trainpane;

namespace Trainpane;

/// <summary>
/// The one window: the mark, the row of keys, and the canvas of movable panels. Overlay
/// mode makes it see-through and always on top; the chrome keeps its space while hidden, so
/// the canvas — and every panel position, a fraction of it — is identical in both modes.
/// </summary>
sealed class MainWindow : Window
{
    private readonly SensorStore sensors;
    private readonly LayoutStore layout = new();
#if PRO
    private readonly ExtrasStore extras = new();
    private readonly RaceCountdownStore raceCountdown = new();
    private readonly WebPageStore webPage = new();
    private readonly GeometryStore landscapeGeometry = new("landscape.geometry.v1", new PanelState(0.5, 0.15));
    private readonly GeometryStore territoryGeometry = new("territory.geometry.v1", new PanelState(0.5, 0.5));
    private readonly AccountStore account = new();
#endif
    private bool transparent;
    private bool distanceKm = Settings.GetBool("distanceUnitKm");
    /// <summary>True while the Plan pane's SHOW key is held, for a plan that hides its clock.</summary>
    private bool peekingClock;
    /// <summary>The note for each finished workout's activity, by workout id: the only description it gets. Keyed so the next workout starts empty.</summary>
    private readonly Dictionary<string, string> pushNotes = new();

    private readonly Grid root = new();
    private readonly UIElement backdrop = Theme.CrtBackground();
    private readonly DockPanel titleRow = new() { Height = 44, LastChildFill = false };
    private readonly DockPanel controls = new() { Margin = new Thickness(0, 0, 0, 6) };
    private readonly Grid canvasArea = new() { MinHeight = 320 };
    private readonly Border canvasFill = new();
    private readonly Border canvasGrid = new() { IsHitTestVisible = false };
    private readonly Border canvasScanlines = new() { Background = Theme.Scanlines(4, 0.14), IsHitTestVisible = false };
    private readonly Border canvasBorder = new() { BorderThickness = new Thickness(2), IsHitTestVisible = false };
    private readonly Canvas panelLayer = new() { ClipToBounds = false };
    private readonly StackPanel emptyState = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
    private readonly WrapPanel minimizedBar = new() { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8) };
    /// <summary>Minimized chips dragged out of the bar onto the canvas, and the one being dragged.</summary>
    private readonly Canvas chipLayer = new() { ClipToBounds = false };
    /// <summary>A press on a chip while customizing, which becomes a drag once it moves.</summary>
    private (PanelId Id, PanelContent Content, Point Start)? chipPress;
    /// <summary>The copy of the chip that follows the pointer during a drag.</summary>
    private MinimizedChip? chipGhost;
    private const double ChipDragThreshold = 4;
    /// <summary>Dropping a chip this close to the bottom puts it back in the minimized bar.</summary>
    private const double BarDropHeight = 44;
    private readonly ChromeButton opaqueButton = new("Exit overlay", "▣", Theme.Cyan, "Ctrl+T") { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12) };

    private readonly ChromeButton workoutKey = new("Workout ▾", "▷", Theme.Lime);
    private readonly ChromeButton stopKey = new("Stop ▾", "■", Theme.Red);
    private readonly ChromeButton devicesKey = new("Devices", "◎", Theme.Cyan, "Ctrl+D");
    private readonly ChromeButton customizeKey = new("Customize", "▦");
    private readonly ChromeButton resetKey = new("Reset", "↺");
    private readonly ChromeButton removedKey = new("Removed ▾", "⊟", Theme.Magenta);
    private readonly ChromeButton overlayKey = new("Overlay", "▨", Theme.Cyan, "Ctrl+T");
    private readonly ChromeButton pushKey = new("Push ▾", "⇪", Theme.Orange);
    private readonly ChromeButton helpKey = new("Help ▾", "?");
#if PRO
    private readonly ChromeButton extrasKey = new("Extras ▾", "✎");
    private readonly ChromeButton accountKey = new("Account", "◉");
    private readonly ChromeButton feedbackKey = new("Feedback", "✉");
    /// <summary>Over the panels after the trial, until Not now: paying is optional, so this only asks. Opaque, so the panels underneath neither show nor take clicks until it's closed.</summary>
    private readonly Grid supportAsk = new() { Visibility = Visibility.Collapsed, Background = Theme.Brush(Theme.Void, 0.96) };
    private readonly ChromeButton supportKey = new("Support", "↗", Theme.Lime);
    private readonly ChromeButton notNowKey = new("Not now", "✕");
#endif
    private readonly ChromeButton logKey = new("Log", "≡");
    private readonly ChromeButton quitKey = new("Quit", "✕", Theme.Red);

    private readonly Dictionary<PanelId, (MovablePanel Panel, PanelReadout Readout)> telemetry = new();
    private readonly List<(Popup Popup, Func<string> Signature, Func<UIElement> Build)> popups = new();
    private readonly Dictionary<Popup, string> popupSignatures = new();
    private Popup workoutPopup = null!, stopPopup = null!, devicesPopup = null!, pushPopup = null!, helpPopup = null!, removedPopup = null!;

    /// <summary>Plan files listed when the Workout popover opens, and the last load failure.</summary>
    private string[] planFiles = Array.Empty<string>();
    private string planError = "";
#if PRO
    private readonly Dictionary<ExtraPanelId, IExtraPanel> extraPanels = new();
    private Popup extrasPopup = null!, accountPopup = null!;
#endif
    private bool hadPendingPush;
    private bool ftpPromptOpen;
    private bool quitConfirmed;
    private bool teardownDone;

    public MainWindow()
    {
        sensors = new SensorStore(Dispatcher);
#if PRO
        account.Owner = this;
        Usage.Account = account;
        Usage.Start();
        // A minute of each open extra panel, for usage data (kept only if opted in).
        var usageMinute = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        usageMinute.Tick += (_, _) =>
        {
            foreach (var id in extraPanels.Keys) Usage.PanelOpen(UsagePanelFor(id), 60);
        };
        usageMinute.Start();
#endif
        Title = "TrainPane";
        Icon = AppIcon.Image;
        Width = 1080;
        Height = 760;
        MinWidth = 880;
        MinHeight = 640;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = Theme.Pixel;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        WindowChrome.SetWindowChrome(this, Chrome(normal: true));

        BuildTitleRow();
        BuildControls();
        BuildCanvas();
        var content = new DockPanel { Margin = new Thickness(18, 4, 18, 18) };
        DockPanel.SetDock(titleRow, Dock.Top);
        DockPanel.SetDock(controls, Dock.Top);
        content.Children.Add(titleRow);
        content.Children.Add(controls);
        content.Children.Add(canvasArea);
        root.Children.Add(backdrop);
        root.Children.Add(content);
        opaqueButton.Visibility = Visibility.Collapsed;
        opaqueButton.Click += () => SetTransparent(false);
        WindowChrome.SetIsHitTestVisibleInChrome(opaqueButton, true);
        root.Children.Add(opaqueButton);
        Content = root;

        sensors.Changed += Refresh;
#if PRO
        account.Changed += Refresh;
#endif
        PreviewKeyDown += OnKeyDown;
        PreviewKeyUp += OnKeyUp;
        Activated += (_, _) =>
        {
            KeepAwake.InFront = true;
#if PRO
            // Back from the account page after subscribing: check straight away, so the ask
            // doesn't come back for a supporter.
            if (account.TrialOverUnpaid) account.RefreshSupport();
#endif
        };
        Deactivated += (_, _) =>
        {
            KeepAwake.InFront = false;
#if PRO
            (extraPanels.GetValueOrDefault(ExtraPanelId.Territory) as TerritoryPanel)?.LostFocus();
#endif
        };
        StateChanged += (_, _) =>
        {
            // A maximized borderless window reaches past the screen by its resize border.
            root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        };
        Loaded += (_, _) => OnLoaded();
        Refresh();
    }

    private static WindowChrome Chrome(bool normal) => new()
    {
        CaptionHeight = normal ? 48 : 0,
        ResizeBorderThickness = normal ? new Thickness(6) : new Thickness(0),
        GlassFrameThickness = new Thickness(0),
        CornerRadius = new CornerRadius(0),
        UseAeroCaptionButtons = false,
    };

    private async void OnLoaded()
    {
        sensors.StartBluetooth();
        await Task.Delay(300);
        if (Settings.GetInt(Onboarding.CompletedKey) < Onboarding.Version)
        {
            ShowOnboarding();
        }
        else
        {
#if PRO
            // Not over the setup window; a crash from before it is offered next launch.
            await Task.Delay(700);
            CrashReporter.CheckAtLaunch(this, account);
#endif
        }
    }

    private void ShowOnboarding()
    {
#if PRO
        Onboarding.Show(this, sensors, account, () => distanceKm, km => SetKm(km));
#else
        Onboarding.Show(this, sensors, () => distanceKm, km => SetKm(km));
#endif
    }

    // MARK: Building

    private void BuildTitleRow()
    {
        // Misregistered color channels, the way a cheap CRT rendered big type.
        var brand = new Grid { VerticalAlignment = VerticalAlignment.Center };
        foreach (var (color, dx, dy) in new[] { (Theme.Cyan, -2, -2), (Theme.Magenta, 2, 2), (Theme.Ink, 0, 0) })
        {
            var mark = Theme.Text("TRAINPANE", 21, Theme.Brush(color), FontWeights.Black);
            mark.RenderTransform = new TranslateTransform(dx, dy);
            brand.Children.Add(mark);
        }
        DockPanel.SetDock(brand, Dock.Left);
        titleRow.Children.Add(brand);

        var windowKeys = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var minimize = WindowKey("─", () => WindowState = WindowState.Minimized);
        var maximize = WindowKey("▢", () => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
        var close = WindowKey("✕", Close);
        windowKeys.Children.Add(minimize);
        windowKeys.Children.Add(maximize);
        windowKeys.Children.Add(close);
        DockPanel.SetDock(windowKeys, Dock.Right);
        titleRow.Children.Add(windowKeys);
    }

    private static Border WindowKey(string glyph, Action action)
    {
        var text = Theme.Text(glyph, 12, Theme.InkMuted, FontWeights.Bold);
        text.HorizontalAlignment = HorizontalAlignment.Center;
        text.VerticalAlignment = VerticalAlignment.Center;
        var key = new Border { Width = 34, Height = 26, Background = Brushes.Transparent, Child = text, Cursor = Cursors.Hand, Margin = new Thickness(2, 0, 0, 0) };
        WindowChrome.SetIsHitTestVisibleInChrome(key, true);
        key.MouseEnter += (_, _) => { key.Background = Theme.Brush(Theme.Panel); text.Foreground = Theme.InkBrush; };
        key.MouseLeave += (_, _) => { key.Background = Brushes.Transparent; text.Foreground = Theme.InkMuted; };
        key.MouseLeftButtonUp += (_, e) => { e.Handled = true; action(); };
        return key;
    }

    private void BuildControls()
    {
        // The left keys wrap to a second row in a narrow window rather than slide under the right ones.
        var left = new WrapPanel();
        var right = new StackPanel { Orientation = Orientation.Horizontal };
#if PRO
        var leftKeys = new[] { workoutKey, stopKey, devicesKey, customizeKey, resetKey, removedKey, extrasKey, overlayKey, pushKey };
        var rightKeys = new[] { accountKey, helpKey, feedbackKey, logKey, quitKey };
#else
        var leftKeys = new[] { workoutKey, stopKey, devicesKey, customizeKey, resetKey, removedKey, overlayKey, pushKey };
        var rightKeys = new[] { helpKey, logKey, quitKey };
#endif
        foreach (var key in leftKeys)
        {
            key.Margin = new Thickness(0, 0, 10, 6);
            left.Children.Add(key);
        }
        foreach (var key in rightKeys)
        {
            key.Margin = new Thickness(10, 0, 0, 6);
            right.Children.Add(key);
        }
        DockPanel.SetDock(right, Dock.Right);
        right.VerticalAlignment = VerticalAlignment.Top;
        controls.Children.Add(right);
        controls.Children.Add(left);

        workoutPopup = Popover(workoutKey, 270, WorkoutSignature, WorkoutPopover);
        stopPopup = Popover(stopKey, 270, StopSignature, StopPopover);
        devicesPopup = Popover(devicesKey, 470, DevicesSignature, DevicesPopover);
        pushPopup = Popover(pushKey, 430, PushSignature, PushPopover);
        helpPopup = Popover(helpKey, 240, () => "", HelpPopover);
        removedPopup = Popover(removedKey, 230, () => string.Join(",", layout.Removed), RemovedPopover);
#if PRO
        extrasPopup = Popover(extrasKey, 230, () => string.Join(",", ExtraPanels.Offered.Select(extras.Contains)), ExtrasPopover);
        accountPopup = Popover(accountKey, 430, AccountSignature, AccountPopover);
        extrasKey.Click += () => Open(extrasPopup);
        accountKey.Click += () => Open(accountPopup);
        feedbackKey.Click += () => Feedback.Compose(sensors.ConnectedDeviceNames);
#endif

        workoutKey.Click += () =>
        {
            planFiles = PlanLibrary.List(zwo: true);
            planError = "";
            Open(workoutPopup);
        };
        stopKey.Click += () =>
        {
            planFiles = PlanLibrary.List(zwo: true);
            planError = "";
            Open(stopPopup);
        };
        devicesKey.Click += () => Open(devicesPopup);
        customizeKey.Click += () =>
        {
            layout.Customizing = !layout.Customizing;
            Refresh();
        };
        resetKey.Click += () =>
        {
            layout.Reset();
            Refresh();
        };
        overlayKey.Click += () => SetTransparent(true);
        pushKey.Click += () => Open(pushPopup);
        helpKey.Click += () => Open(helpPopup);
        removedKey.Click += () => Open(removedPopup);
        logKey.Click += ExportLog;
        quitKey.Click += Close;
    }

    private void BuildCanvas()
    {
        canvasArea.Children.Add(canvasFill);
        canvasArea.Children.Add(canvasGrid);
        canvasArea.Children.Add(canvasScanlines);
        canvasArea.Children.Add(canvasBorder);
        var signal = Theme.Text("◎ NO SIGNAL", 17, Theme.Brush(Theme.Magenta), FontWeights.Black);
        signal.Effect = Theme.Phosphor(Theme.Magenta, 9);
        signal.HorizontalAlignment = HorizontalAlignment.Center;
        var hint = Theme.Text("Connect a sensor", 10, Theme.InkFaint);
        hint.HorizontalAlignment = HorizontalAlignment.Center;
        hint.Margin = new Thickness(0, 8, 0, 0);
        emptyState.Children.Add(signal);
        emptyState.Children.Add(hint);
        canvasArea.Children.Add(emptyState);
        canvasArea.Children.Add(panelLayer);
        canvasArea.Children.Add(chipLayer);
        canvasArea.Children.Add(minimizedBar);
#if PRO
        BuildSupportAsk();
#endif
        canvasArea.SizeChanged += (_, _) => LayoutPanels();
        // Chips are rebuilt on every refresh, so the canvas, which isn't, runs their drags.
        canvasArea.PreviewMouseLeftButtonDown += OnChipPress;
        canvasArea.PreviewMouseMove += OnChipDrag;
        canvasArea.PreviewMouseLeftButtonUp += OnChipDrop;
        canvasArea.LostMouseCapture += (_, _) =>
        {
            if (chipGhost == null) return;
            EndChipDrag();
            Refresh();
        };
    }

#if PRO
    private void BuildSupportAsk()
    {
        var center = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 460 };
        var headline = Theme.Text("♥ SUPPORT TRAINPANE", 17, Theme.Brush(Theme.Magenta), FontWeights.Black);
        headline.Effect = Theme.Phosphor(Theme.Magenta, 9);
        headline.HorizontalAlignment = HorizontalAlignment.Center;
        var detail = Theme.Text("YOUR 30-DAY TRIAL IS OVER, AND TRAINPANE KEEPS WORKING EITHER WAY. IF IT'S EARNED A PLACE IN YOUR TRAINING, $1.99 A MONTH KEEPS IT GOING", 10, Theme.InkMuted);
        detail.HorizontalAlignment = HorizontalAlignment.Center;
        detail.TextAlignment = TextAlignment.Center;
        detail.TextWrapping = TextWrapping.Wrap;
        detail.Margin = new Thickness(0, 14, 0, 14);
        var keys = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var key in new[] { supportKey, notNowKey })
        {
            key.Margin = new Thickness(5, 0, 5, 0);
            keys.Children.Add(key);
        }
        center.Children.Add(headline);
        center.Children.Add(detail);
        center.Children.Add(keys);
        supportAsk.Children.Add(center);
        canvasArea.Children.Add(supportAsk);
        // Subscribing happens on the account page, never in the app.
        supportKey.Click += account.SupportFromAsk;
        notNowKey.Click += account.DismissSupportAsk;
    }
#endif

    /// <summary>
    /// The trial is over without a subscription and the ask hasn't been closed this week:
    /// supportAsk covers the panels until Not now. Never in the middle of a workout.
    /// </summary>
    private bool AskingForSupport =>
#if PRO
        account.ShouldAskForSupport && !sensors.Snapshot.WorkoutActive;
#else
        false;
#endif

    // MARK: Popovers

    private Popup Popover(UIElement anchor, double width, Func<string> signature, Func<UIElement> build)
    {
        var popup = new Popup
        {
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 6,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.None,
            Width = width,
        };
        popups.Add((popup, signature, build));
        return popup;
    }

    private void Open(Popup popup)
    {
        foreach (var (other, _, _) in popups) if (other != popup) other.IsOpen = false;
        popupSignatures.Remove(popup);
        RefreshPopup(popup);
        popup.IsOpen = true;
    }

    private void RefreshPopup(Popup popup)
    {
        var (_, signature, build) = popups.First(entry => entry.Popup == popup);
        var current = signature();
        if (popupSignatures.TryGetValue(popup, out var shown) && shown == current) return;
        popupSignatures[popup] = current;
        popup.Child = new Border
        {
            Background = Theme.Brush(Theme.Void),
            BorderBrush = Theme.Brush(Theme.Ink, 0.3),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14),
            Child = build(),
        };
    }

    private static TextBlock Heading(string text, Color color, double size = 9)
    {
        var heading = Theme.Text(text, size, Theme.Brush(color), FontWeights.Black);
        heading.Margin = new Thickness(0, 0, 0, 8);
        return heading;
    }

    private static TextBlock Note(string text, Brush? brush = null, double size = 9)
    {
        var note = Theme.Text(text, size, brush ?? Theme.InkFaint);
        note.TextWrapping = TextWrapping.Wrap;
        note.TextTrimming = TextTrimming.None;
        note.Margin = new Thickness(0, 0, 0, 8);
        return note;
    }

    private static ChromeButton Key(string title, string glyph, Color? tint, Action action, double bottom = 8)
    {
        var key = new ChromeButton(title, glyph, tint) { Margin = new Thickness(0, 0, 0, bottom) };
        key.Click += action;
        return key;
    }

    private static Border Divider() => new() { Height = 1, Background = Theme.InkFaint, Margin = new Thickness(0, 2, 0, 10) };

    /// <summary>The FTP tests, listed above the plan files.</summary>
    private static readonly WorkoutPlan[] BuiltinPlans = TrainpaneMethods.BuiltinPlans();

    private string WorkoutSignature() => planError + string.Join(",", planFiles) + sensors.Snapshot.WorkoutActive;

    private UIElement WorkoutPopover()
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading("Start workout", Theme.Ink).Faint());
        stack.Children.Add(Key("Run", "▷", Theme.Lime, () => { sensors.StartWorkout(WorkoutMode.Running); workoutPopup.IsOpen = false; }));
        stack.Children.Add(Key("Ride", "◍", Theme.Lime, () => { sensors.StartWorkout(WorkoutMode.Biking); workoutPopup.IsOpen = false; }));
        // Band-pull swim work: heart rate only, pushed as a generic workout.
        stack.Children.Add(Key("Mock swim", "≈", Theme.Lime, () => { sensors.StartWorkout(WorkoutMode.MockSwim); workoutPopup.IsOpen = false; }));
        stack.Children.Add(Divider());
        PlanSection(stack, "Plans");
        stack.Children.Add(Key("Create…", "✎", Theme.Violet, () =>
        {
            workoutPopup.IsOpen = false;
            WorkoutCreatorWindow.Show(this, sensors);
        }));
        return stack;
    }

    private string StopSignature() =>
        planError + string.Join(",", planFiles) + sensors.Snapshot.WorkoutMode + sensors.Plan?.Name();

    /// <summary>
    /// Under Stop: finish the workout, or keep it recording and change what drives it — leave
    /// the plan to ride or run free, or pick up another plan from here.
    /// </summary>
    private UIElement StopPopover()
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading("Workout", Theme.Ink).Faint());
        stack.Children.Add(Key("Finish workout", "■", Theme.Red, () => { stopPopup.IsOpen = false; sensors.StopWorkout(); }));
        if (sensors.Plan != null)
        {
            var free = sensors.Snapshot.WorkoutMode == WorkoutMode.Running ? "End plan · Free run" : "End plan · Free ride";
            stack.Children.Add(Key(free, "◍", Theme.Lime, () => { sensors.EndPlan(); stopPopup.IsOpen = false; }));
        }
        // A mock swim has no plans to follow.
        if (sensors.Snapshot.WorkoutMode != WorkoutMode.MockSwim)
        {
            stack.Children.Add(Divider());
            PlanSection(stack, sensors.Plan == null ? "Start a plan" : "Switch plan");
        }
        return stack;
    }

    /// <summary>
    /// The plan library: the FTP tests and the plan files, to start a workout from or, during
    /// one, to take up from here. Only plans for the running workout's sport are offered; a file
    /// is only read when picked, so a wrong one says so then.
    /// </summary>
    private void PlanSection(StackPanel stack, string heading)
    {
        stack.Children.Add(Heading(heading, Theme.Ink).Faint());
        stack.Children.Add(FtpRow());
        // Built in, so they are there with no files: the FTP tests.
        foreach (var plan in BuiltinPlans.Where(sensors.Fits))
        {
            stack.Children.Add(Key(plan.Name(), "▲", Theme.Amber, () => StartPlan(plan)));
        }
        if (planFiles.Length == 0)
        {
            stack.Children.Add(Note($"No .json or .zwo files in {PlanLibrary.Directory}"));
        }
        else
        {
            // Labelled by file: a plan is validated when it is started, so one bad file never
            // hides the rest of the library.
            foreach (var path in planFiles)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(Key(Path.GetFileNameWithoutExtension(path), "▦", Theme.Amber, () => StartPlan(path)));
                // The creator writes TrainPane's own format; a Zwift file only rides.
                if (!PlanLibrary.IsZwo(path) && !sensors.Snapshot.WorkoutActive)
                {
                    var edit = new ChromeButton("✎", click: () =>
                    {
                        workoutPopup.IsOpen = false;
                        WorkoutCreatorWindow.Show(this, sensors, path);
                    })
                    { Margin = new Thickness(6, 0, 0, 8) };
                    edit.ToolTip = "Edit in the workout creator";
                    row.Children.Add(edit);
                }
                // Not mid-workout, when the list is for switching plans.
                if (!sensors.Snapshot.WorkoutActive)
                {
                    var delete = new ChromeButton("✕", click: () => DeletePlanFile(path)) { Margin = new Thickness(6, 0, 0, 8) };
                    delete.ToolTip = "Delete";
                    row.Children.Add(delete);
                }
                stack.Children.Add(row);
            }
        }
        stack.Children.Add(Key("Open…", "▸", null, OpenPlanFile));
        if (planError.Length > 0) stack.Children.Add(Note(planError, Theme.Brush(Theme.Red)));
    }

    /// <summary>
    /// From the Workout list, without opening the creator: to the Recycle Bin, after asking,
    /// then the list again without it.
    /// </summary>
    private void DeletePlanFile(string path)
    {
        workoutPopup.IsOpen = false;
        var choice = Dialogs.Ask(this, $"Delete {Path.GetFileNameWithoutExtension(path)}?", "The plan moves to the Recycle Bin.",
            new[] { "Delete", "Cancel" }, new[] { Theme.Red });
        if (choice != 0) return;
        try
        {
            PlanLibrary.Recycle(path);
            SessionLog.Shared.Info("plan", $"Deleted {path}");
        }
        catch (Exception error)
        {
            SessionLog.Shared.Error("plan", $"Cannot delete {path}: {error.Message}");
            Dialogs.Tell(this, "Cannot delete the plan", error.Message);
        }
        planFiles = PlanLibrary.List(zwo: true);
        planError = "";
        Open(workoutPopup);
    }

    /// <summary>The FTP for .zwo plans, which give power as a share of it. FTP tests fill it in.</summary>
    private UIElement FtpRow()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        var label = Theme.Text("FTP", 9, Theme.InkFaint, FontWeights.Black);
        label.VerticalAlignment = VerticalAlignment.Center;
        label.Margin = new Thickness(0, 0, 8, 0);
        var ftp = Settings.GetInt(PlanLibrary.FtpKey);
        var field = Forms.Field("Your FTP in watts, for Zwift .zwo plans", ftp > 0 ? ftp.ToString() : "", 10);
        field.Width = 60;
        field.TextChanged += (_, _) =>
        {
            if (int.TryParse(field.Text.Trim(), out var watts) && watts is > 0 and <= 2000) Settings.Set(PlanLibrary.FtpKey, watts);
            else if (field.Text.Trim().Length == 0) Settings.Remove(PlanLibrary.FtpKey);
        };
        var unit = Theme.Text("W", 9, Theme.InkFaint, FontWeights.Black);
        unit.VerticalAlignment = VerticalAlignment.Center;
        unit.Margin = new Thickness(6, 0, 0, 0);
        row.Children.Add(label);
        row.Children.Add(field);
        row.Children.Add(unit);
        return row;
    }

    /// <summary>The FTP test result last copied into the .zwo FTP, so each new result is copied once.</summary>
    private int? copiedFtpResult;

    /// <summary>The popover plans are picked from: Workout before a workout, Stop during one.</summary>
    private Popup PlanPopup => sensors.Snapshot.WorkoutActive ? stopPopup : workoutPopup;

    private void StartPlan(WorkoutPlan plan)
    {
        if (!sensors.Fits(plan))
        {
            planError = $"That plan is for a {(plan.Sport() == PlanSport.Bike ? "ride" : "run")}";
            RefreshPopup(PlanPopup);
            return;
        }
        sensors.StartWorkout(plan);
        planError = "";
        workoutPopup.IsOpen = stopPopup.IsOpen = false;
    }

    private void StartPlan(string path)
    {
        try
        {
            StartPlan(PlanLibrary.Load(path));
        }
        catch (PlanException error)
        {
            planError = error.Message;
            RefreshPopup(PlanPopup);
        }
        catch (Exception error)
        {
            planError = error.Message;
            RefreshPopup(PlanPopup);
        }
    }

    private void OpenPlanFile()
    {
        Directory.CreateDirectory(PlanLibrary.Directory);
        var dialog = new OpenFileDialog { Filter = "Workout plans (*.json, *.zwo)|*.json;*.zwo", InitialDirectory = PlanLibrary.Directory };
        var from = PlanPopup;
        from.IsOpen = false;
        if (dialog.ShowDialog(this) != true) return;
        StartPlan(dialog.FileName);
        if (planError.Length > 0) Open(from);
    }

    private string DevicesSignature() =>
        sensors.Status + Settings.GetBool(SensorStore.ShowAllKey) +
        string.Join(",", sensors.ListedDevices.Select(entry => $"{entry.Peripheral.Address}{entry.Peripheral.Name}{entry.Link}"));

    private UIElement DevicesPopover()
    {
        var showAll = Settings.GetBool(SensorStore.ShowAllKey);
        var stack = new StackPanel();
        var header = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 10) };
        var title = Theme.Text("Connections", 10, Theme.Brush(Theme.Cyan), FontWeights.Black);
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);
        var scan = new ChromeButton("Scan", "◎", Theme.Cyan) { Margin = new Thickness(8, 0, 0, 0) };
        scan.Click += sensors.Scan;
        var all = new ChromeButton(showAll ? "All devices · On" : "All devices", "◇", showAll ? Theme.Violet : null);
        all.Click += () =>
        {
            Settings.Set(SensorStore.ShowAllKey, !showAll);
            sensors.Scan();
        };
        DockPanel.SetDock(scan, Dock.Right);
        DockPanel.SetDock(all, Dock.Right);
        header.Children.Add(scan);
        header.Children.Add(all);
        stack.Children.Add(header);
        stack.Children.Add(StatusPill());
        stack.Children.Add(DeviceList(sensors, () => devicesPopup.IsOpen = false, 132));
        stack.Children.Add(Note(showAll
            ? "Showing every named Bluetooth device. TrainPane reads standard fitness data (heart rate, power, cadence, FTMS, footpods) from whatever you connect."
            : "Showing fitness equipment. Not listed? Turn on All devices.", size: 8));
        return stack;
    }

    /// <summary>Live links first, then advertisers. Shared with the setup window.</summary>
    public static UIElement DeviceList(SensorStore sensors, Action? connected, double height)
    {
        var list = new StackPanel { Margin = new Thickness(8) };
        if (sensors.Peripherals.Count == 0)
        {
            list.Children.Add(Theme.Text(sensors.BluetoothReady ? "No devices found — press Scan" : "Looking for devices…", 10, Theme.InkFaint));
        }
        foreach (var (peripheral, link) in sensors.ListedDevices)
        {
            list.Children.Add(new DeviceRow(peripheral.DisplayName, link, () =>
            {
                if (link == DeviceLink.Mine)
                {
                    sensors.Disconnect(peripheral);
                }
                else
                {
                    sensors.Connect(peripheral);
                    connected?.Invoke();
                }
            }, link == DeviceLink.Mine ? sensors.DeviceDetail(peripheral) : null));
        }
        var scroller = new ScrollViewer { Content = list, Height = height, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var box = Theme.PixelBox(scroller, Theme.Black.Opacity(0.45), Theme.Cyan, padding: new Thickness(0));
        box.Margin = new Thickness(0, 10, 0, 10);
        return box;
    }

    private Color StatusColor()
    {
        var text = sensors.Status.ToLowerInvariant();
        if (text.Contains("unavailable") || text.Contains("failed")) return Theme.Red;
        if (text.StartsWith("connected")) return Theme.Lime;
        if (text.Contains("connecting") || text.Contains("scanning")) return Theme.Amber;
        return Theme.Cyan;
    }

    private UIElement StatusPill()
    {
        var color = StatusColor();
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new Border { Width = 8, Height = 8, Background = Theme.Brush(color), Effect = Theme.Phosphor(color, 5), Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(Theme.Text(sensors.Status, 10, Theme.InkBrush));
        var pill = new Border
        {
            Background = Theme.Brush(Theme.Black, 0.45),
            BorderBrush = Theme.Brush(color),
            BorderThickness = new Thickness(2),
            Padding = new Thickness(10, 5, 10, 5),
            Child = row,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        return pill;
    }

#if PRO
    private UIElement ExtrasPopover()
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading("Optional panels", Theme.Ink).Faint());
        stack.Children.Add(Note("Not tied to a sensor connection", size: 8));
        stack.Children.Add(Divider());
        foreach (var id in ExtraPanels.Offered)
        {
            var on = extras.Contains(id);
            stack.Children.Add(Key(on ? $"{id.Title()} · On" : id.Title(), id.Glyph(), on ? Theme.Violet : null, () =>
            {
                extras.Toggle(id);
                Refresh();
            }));
        }
        return stack;
    }

    private static UsagePanel UsagePanelFor(ExtraPanelId id) => id switch
    {
        ExtraPanelId.Landscape => UsagePanel.Landscape,
        ExtraPanelId.Territory => UsagePanel.Territory,
        ExtraPanelId.WebPage => UsagePanel.WebPage,
        ExtraPanelId.Whiteboard => UsagePanel.Whiteboard,
        ExtraPanelId.Countdown => UsagePanel.Countdown,
        ExtraPanelId.Stopwatch => UsagePanel.Stopwatch,
        _ => UsagePanel.Other,
    };
#endif

    /// <summary>
    /// Every removed panel, in panel order; a click brings it back as it was, minimized or
    /// not. Lists panels whose sensor is not connected too, so nothing is lost.
    /// </summary>
    private UIElement RemovedPopover()
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading("Removed panels", Theme.Ink).Faint());
        stack.Children.Add(Note("Click one to bring it back", size: 8));
        stack.Children.Add(Divider());
        var removed = layout.Removed;
        foreach (var id in removed)
        {
            var panelId = id;
            stack.Children.Add(Key(id.Name(), id.Glyph(), id.Tint(), () =>
            {
                layout.Restore(panelId);
                Refresh();
            }));
        }
        if (removed.Length > 1)
        {
            stack.Children.Add(Key("Bring all back", "↺", null, () =>
            {
                layout.RestoreAll();
                Refresh();
            }));
        }
        return stack;
    }

    private UIElement HelpPopover()
    {
        var stack = new StackPanel();
        stack.Children.Add(Key("Setup & Safety…", "▶", null, () =>
        {
            helpPopup.IsOpen = false;
            Settings.Set(Onboarding.CompletedKey, 0);
            ShowOnboarding();
        }));
        stack.Children.Add(Key("Plans folder", "▸", null, () =>
        {
            helpPopup.IsOpen = false;
            Directory.CreateDirectory(PlanLibrary.Directory);
            Shell.Open(PlanLibrary.Directory);
        }));
#if PRO
        stack.Children.Add(Key(Usage.Enabled ? "Share usage data · On" : "Share usage data", "◇", Usage.Enabled ? Theme.Lime : null, () =>
        {
            Usage.SetEnabled(!Usage.Enabled);
            RefreshPopup(helpPopup);
        }));
        stack.Children.Add(Key("What's new", "↗", null, () =>
        {
            helpPopup.IsOpen = false;
            Shell.Open($"https://trainpane.com/changes/#v{AppPaths.Version}");
        }));
        stack.Children.Add(Key("Equipment reports…", "▤", null, () =>
        {
            helpPopup.IsOpen = false;
            EquipmentReportsWindow.Show(this, sensors, account);
        }));
        stack.Children.Add(Key("Email Support…", "✉", null, () =>
        {
            helpPopup.IsOpen = false;
            Shell.Open("mailto:support@trainpane.com");
        }, 0));
#endif
        return stack;
    }

#if PRO
    /// <summary>Connect Strava, or, while every athlete spot in the beta is taken, the waitlist.</summary>
    private UIElement StravaKey(bool spaced = false)
    {
        if (account.StravaWaitlisted) return Note("On the Strava waitlist");
        if (!account.StravaFull)
        {
            return new ConnectWithStravaButton(account.ConnectStrava) { Margin = new Thickness(0, 0, spaced ? 8 : 0, 8) };
        }
        var key = Key("Join Strava waitlist", "⧗", Theme.Orange, account.JoinStravaWaitlist);
        return spaced ? key.Spaced() : key;
    }

    private string AccountSignature() =>
        $"{account.State}{account.Email}{account.StravaConnected}{account.StravaFull}{account.StravaWaitlisted}{account.User?.Strava.AthleteName}{account.User?.Ftp}{account.Status}{account.Busy}";

    private UIElement AccountPopover()
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading("TrainPane account", Theme.Lime, 10));
        switch (account.State)
        {
            case AccountState.NotConfigured:
                stack.Children.Add(Note($"No TrainPane server configured — write {AccountConfig.FilePath}"));
                break;
            case AccountState.SignedOut:
                stack.Children.Add(Note("Sign in with email or Google to upload workouts to Strava", Theme.InkMuted));
                stack.Children.Add(Key("Sign in", "⎆", Theme.Lime, account.SignIn));
                break;
            default:
            {
                var rows = new StackPanel();
                rows.Children.Add(PushRow("Signed in", account.Email.Length == 0 ? "yes" : account.Email));
                rows.Children.Add(PushRow("Strava", account.StravaConnected ? account.User?.Strava.AthleteName ?? "connected" : "not connected"));
                rows.Children.Add(PushRow("FTP", account.User?.Ftp is ApiFtp ftp ? $"{ftp.Watts} W · {(ftp.Test == "ramp" ? "ramp test" : "20-min test")}" : "no test yet"));
                var box = Theme.PixelBox(rows, Theme.Black.Opacity(0.45), Theme.Lime);
                box.Margin = new Thickness(0, 0, 0, 10);
                stack.Children.Add(box);
                stack.Children.Add(account.StravaConnected
                    ? Key("Disconnect Strava", "✕", null, account.DisconnectStrava)
                    : StravaKey());
                var row = new WrapPanel();
                row.Children.Add(Key("Subscription", "↗", null, account.OpenAccountPage).Spaced());
                row.Children.Add(Key("Login settings", "⚙", null, account.OpenLoginSettings).Spaced());
                row.Children.Add(Key("Delete account", "✕", Theme.Red, ConfirmDeleteAccount).Spaced());
                row.Children.Add(Key("Sign out", "⎋", null, account.SignOut).Spaced());
                stack.Children.Add(row);
                break;
            }
        }
        if (account.Status.Length > 0) stack.Children.Add(Note(account.Status, Theme.InkMuted));
        return stack;
    }

    private void ConfirmDeleteAccount()
    {
        accountPopup.IsOpen = false;
        var choice = Dialogs.Ask(this, "Delete your TrainPane account?",
            "This disconnects Strava and deletes every workout TrainPane holds. Activities already on Strava stay there. This can't be undone.",
            new[] { "Delete Account", "Cancel" }, new[] { Theme.Red }, accent: Theme.Red);
        if (choice == 0) account.DeleteAccount();
    }
#endif

    private static UIElement PushRow(string label, string value)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var name = Theme.Text(label, 9, Theme.InkFaint, FontWeights.Black);
        name.Width = 78;
        DockPanel.SetDock(name, Dock.Left);
        row.Children.Add(name);
        var text = Theme.Text(value, 10, Theme.InkBrush, FontWeights.Bold, upper: false);
        text.TextWrapping = TextWrapping.Wrap;
        row.Children.Add(text);
        return row;
    }

    private string PushSignature()
    {
#if PRO
        var job = account.Job;
        return $"{sensors.PendingPush?.GetHashCode()}{sensors.PushStatus}{account.State}{account.StravaConnected}{account.StravaFull}{account.StravaWaitlisted}{account.WebhookConfigured}{account.Status}{account.Busy}{job?.Status}{job?.WorkoutId}";
#else
        return $"{sensors.PendingPush?.GetHashCode()}{sensors.PushStatus}";
#endif
    }

#if PRO
    private const string PushHeading = "Push to Strava?";
#else
    private const string PushHeading = "Push workout?";
#endif

    /// <summary>
    /// Opens by itself when a workout ends: shows what would be sent, then pushes it to Strava
    /// through the TrainPane account (or the webhook in push.json), or trashes it.
    /// </summary>
    private UIElement PushPopover()
    {
        var stack = new StackPanel();
        if (sensors.PendingPush is not WorkoutRecording recording) return stack;
        var payload = recording.Payload();
        stack.Children.Add(Heading(PushHeading, Theme.Orange, 10));
        var rows = new StackPanel();
        if (recording.FtpEstimate() is FtpEstimate ftp)
        {
            rows.Children.Add(PushRow("FTP", $"{ftp.FtpWatts} W · {Math.Round(ftp.Factor * 100)}% of best {ftp.WindowSeconds / 60}-min power, {Math.Round(ftp.BestWatts)} W"));
        }
        rows.Children.Add(PushRow("Activity", $"{payload.Name} · {payload.SportType}"));
        rows.Children.Add(PushRow("Start", payload.StartDateLocal));
        rows.Children.Add(PushRow("Elapsed", TrainpaneMethods.FormatClock(payload.ElapsedTime)));
        rows.Children.Add(PushRow("Working", TrainpaneMethods.FormatClock(payload.MovingTime)));
        rows.Children.Add(PushRow("Distance", $"{payload.Distance / 1000:0.00} km · {payload.Distance / 1609.344:0.00} mi"));
        var summary = payload.Summary;
        if (summary.AvgPowerWatts > 0) rows.Children.Add(PushRow("Power", $"avg {(int)summary.AvgPowerWatts} W · max {(int)summary.MaxPowerWatts} W"));
        if (summary.AvgHeartRateBpm > 0) rows.Children.Add(PushRow("Heart", $"avg {(int)summary.AvgHeartRateBpm} · max {(int)summary.MaxHeartRateBpm} bpm"));
        if (summary.AvgCadenceRpm > 0) rows.Children.Add(PushRow("Cadence", $"avg {(int)summary.AvgCadenceRpm} rpm"));
        rows.Children.Add(PushRow("Samples", $"{payload.Samples.Length} sent of {summary.SampleCount} recorded"));
        var box = Theme.PixelBox(rows, Theme.Black.Opacity(0.45), Theme.Orange);
        box.Margin = new Thickness(0, 0, 0, 10);
        stack.Children.Add(box);
        // The activity's description: nothing unless the athlete writes something.
        var workoutId = payload.WorkoutId;
        var note = Forms.Field("Note for the activity (optional)", pushNotes.GetValueOrDefault(workoutId, ""), 10);
        note.MaxLength = 2000;
        note.AcceptsReturn = true;
        note.TextWrapping = TextWrapping.Wrap;
        note.MinHeight = 44;
        note.Margin = new Thickness(0, 0, 0, 10);
        note.TextChanged += (_, _) =>
        {
            pushNotes.Clear();
            pushNotes[workoutId] = note.Text;
            recording.SetNote(note.Text);
        };
        stack.Children.Add(note);
        var actions = new WrapPanel();
#if PRO
        if (account.State == AccountState.SignedIn && EquipmentSection() is UIElement equipment) stack.Children.Add(equipment);

        if (account.State == AccountState.SignedIn)
        {
            var job = account.Job?.WorkoutId == payload.WorkoutId ? account.Job : null;
            if (account.Status.Length > 0)
            {
                var busy = account.Busy || job?.IsUploading == true;
                stack.Children.Add(Note((busy ? "◌ " : "") + account.Status, Theme.InkMuted));
            }
            switch (job?.Status)
            {
                case null:
                    // No Strava but a webhook: the workout goes to the webhook only.
                    actions.Children.Add(account.StravaConnected
                        ? Key("Push to Strava", "⇪", Theme.Lime, () => { account.Push(recording); Usage.WorkoutOutcome(UsageOutcome.Pushed); SendEquipmentReport(); }).Spaced()
                        : account.WebhookConfigured
                            ? Key("Push", "⇪", Theme.Lime, () => { account.Push(recording); Usage.WorkoutOutcome(UsageOutcome.Pushed); SendEquipmentReport(); }).Spaced()
                            : StravaKey(spaced: true));
                    break;
                case "complete":
                    if (job.StravaActivityUrl is string link)
                    {
                        actions.Children.Add(Key("View on Strava", "↗", Theme.StravaOrange, () => Shell.Open(link)).Spaced());
                    }
                    break;
            }
            actions.Children.Add(Key("Save TCX…", "↓", null, () => SaveTcx(recording, payload)).Spaced());
            actions.Children.Add(Key(job == null ? "Trash" : "Done", job == null ? "✕" : "✓", job == null ? Theme.Red : null, () =>
            {
                // Pushing already sent it; a resend is answered with the same report.
                if (job == null)
                {
                    SendEquipmentReport();
                    Usage.WorkoutOutcome(UsageOutcome.Trashed);
                }
                equipmentVerdicts.Clear();
                equipmentNotes.Clear();
                account.ForgetJob();
                sensors.DiscardPendingPush();
                pushPopup.IsOpen = false;
            }).Spaced());
        }
        else
        {
            WebhookActions(stack, actions, recording, payload);
        }
#else
        WebhookActions(stack, actions, recording, payload);
#endif
        stack.Children.Add(actions);
        return stack;
    }

    /// <summary>Push to the webhook in push.json, save a TCX file, or trash the workout.</summary>
    private void WebhookActions(StackPanel stack, WrapPanel actions, WorkoutRecording recording, WorkoutPushPayload payload)
    {
        if (sensors.PushStatus.Length > 0) stack.Children.Add(Note(sensors.PushStatus, Theme.InkMuted));
        actions.Children.Add(Key("Push to webhook", "⇪", Theme.Lime, () =>
        {
            sensors.PushPendingWorkout();
#if PRO
            Usage.WorkoutOutcome(UsageOutcome.Pushed);
#endif
        }).Spaced());
        actions.Children.Add(Key("Save TCX…", "↓", null, () => SaveTcx(recording, payload)).Spaced());
        actions.Children.Add(Key("Trash", "✕", Theme.Red, () =>
        {
#if PRO
            Usage.WorkoutOutcome(UsageOutcome.Trashed);
#endif
            sensors.DiscardPendingPush();
            pushPopup.IsOpen = false;
        }).Spaced());
    }

#if PRO

    /// <summary>The athlete's word on each device the finished workout used, by device id, and the note under a ✕.</summary>
    private readonly Dictionary<string, bool> equipmentVerdicts = new();
    private readonly Dictionary<string, string> equipmentNotes = new();

    /// <summary>
    /// Each device the workout used, to mark as worked or not, and the setting that sends the
    /// marks (with how each device held up) to TrainPane for the supported hardware list.
    /// </summary>
    private UIElement? EquipmentSection()
    {
        var devices = sensors.Equipment.WorkoutDevices();
        if (devices.Length == 0) return null;
        var rows = new StackPanel();
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var worked = Theme.Text("WORKED?", 9, Theme.InkFaint, FontWeights.Black);
        DockPanel.SetDock(worked, Dock.Right);
        head.Children.Add(worked);
        head.Children.Add(Theme.Text("EQUIPMENT", 9, Theme.InkFaint, FontWeights.Black));
        rows.Children.Add(head);
        foreach (var device in devices)
        {
            var id = device.Id;
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var keys = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            keys.Children.Add(VerdictKey("✓", id, true, Theme.Lime));
            keys.Children.Add(VerdictKey("✕", id, false, Theme.Red));
            DockPanel.SetDock(keys, Dock.Right);
            row.Children.Add(keys);
            var label = new StackPanel();
            label.Children.Add(Theme.Text(device.Name.Length == 0 ? "Unnamed device" : device.Name, 10, Theme.InkBrush, FontWeights.Bold));
            label.Children.Add(Theme.Text(RoleText(device.Roles), 8, Theme.InkMuted, FontWeights.Bold));
            row.Children.Add(label);
            rows.Children.Add(row);
            if (equipmentVerdicts.TryGetValue(id, out var ok) && !ok)
            {
                var note = Forms.Field("What went wrong? (optional)", equipmentNotes.GetValueOrDefault(id, ""), 10);
                note.MaxLength = 200;
                note.Margin = new Thickness(0, 0, 0, 6);
                note.TextChanged += (_, _) => equipmentNotes[id] = note.Text;
                rows.Children.Add(note);
            }
        }
        var share = new CheckBox
        {
            Content = Theme.Text("Share equipment reports with TrainPane", 9, Theme.InkMuted, FontWeights.Bold, upper: false),
            IsChecked = Settings.GetBool(SensorStore.ShareEquipmentKey),
            Margin = new Thickness(0, 4, 0, 0),
            ToolTip = "Sends which devices this workout used, their make and firmware, how often they dropped, and your ✓ or ✕. No workout data. Help → Equipment reports… shows what was sent.",
        };
        share.Checked += (_, _) => Settings.Set(SensorStore.ShareEquipmentKey, true);
        share.Unchecked += (_, _) => Settings.Set(SensorStore.ShareEquipmentKey, false);
        rows.Children.Add(share);
        var box = Theme.PixelBox(rows, Theme.Black.Opacity(0.35), Theme.Ink.Opacity(0.3));
        box.Margin = new Thickness(0, 0, 0, 10);
        return box;
    }

    private Border VerdictKey(string glyph, string id, bool worked, Color tint)
    {
        var lit = equipmentVerdicts.TryGetValue(id, out var current) && current == worked;
        var text = Theme.Text(glyph, 11, lit ? Theme.Brush(Theme.PanelDark) : Theme.Brush(tint), FontWeights.Black);
        text.HorizontalAlignment = HorizontalAlignment.Center;
        var key = new Border
        {
            Child = text,
            Width = 26,
            Height = 20,
            Margin = new Thickness(4, 0, 0, 0),
            Background = lit ? Theme.Brush(tint) : Theme.Brush(Theme.Panel),
            BorderBrush = Theme.Brush(tint, 0.6),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
        };
        key.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            // A second press on the lit key clears the mark.
            if (lit) equipmentVerdicts.Remove(id); else equipmentVerdicts[id] = worked;
            RefreshPopup(pushPopup);
        };
        return key;
    }

    public static string RoleText(EquipmentRole[] roles) => string.Join(" · ", roles.Select(role => role switch
    {
        EquipmentRole.HeartRate => "heart rate",
        EquipmentRole.Erg => "ERG",
        _ => role.ToString().ToLowerInvariant(),
    }));

    /// <summary>Sends the equipment report for the finished workout when sharing is on. Once per workout: the API keeps the first.</summary>
    private void SendEquipmentReport()
    {
        var verdicts = sensors.Equipment.WorkoutDevices()
            .Select(device => new EquipmentVerdict(device.Id, equipmentVerdicts.TryGetValue(device.Id, out var ok) ? ok : null, equipmentNotes.GetValueOrDefault(device.Id, "")))
            .ToArray();
        if (sensors.EquipmentReport(verdicts) is string json) account.SendEquipmentReport(json);
    }
#endif

    // MARK: Files

    /// <summary>Saves a copy of this session's log wherever the athlete picks — to attach to a bug report, say.</summary>
    private void ExportLog()
    {
        var log = SessionLog.Shared;
        var dialog = new SaveFileDialog
        {
            FileName = Path.GetFileName(log.FilePath),
            Filter = "Log files (*.log)|*.log",
            InitialDirectory = AppPaths.Desktop,
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            log.Export(dialog.FileName);
            log.Info("log", $"Exported to {dialog.FileName}");
        }
        catch (Exception error)
        {
            log.Error("log", $"Export to {dialog.FileName} failed: {error.Message}");
            Dialogs.Tell(this, "The log could not be saved", error.Message);
        }
    }

    /// <summary>Saves the finished workout as a TCX file for uploading by hand. Every sample is kept.</summary>
    private void SaveTcx(WorkoutRecording recording, WorkoutPushPayload payload)
    {
        var log = SessionLog.Shared;
        // "2026-10-06T17:30:05" → "TrainPane 2026-10-06 1730 Indoor ride.tcx"
        var stamp = payload.StartDateLocal[..Math.Min(16, payload.StartDateLocal.Length)].Replace("T", " ").Replace(":", "");
        var dialog = new SaveFileDialog
        {
            FileName = $"TrainPane {stamp} {payload.Name}.tcx",
            Filter = "TCX files (*.tcx)|*.tcx",
            InitialDirectory = AppPaths.Downloads,
        };
        pushPopup.IsOpen = false;
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, recording.Tcx());
            log.Info("workout", $"Saved TCX to {dialog.FileName}");
        }
        catch (Exception error)
        {
            log.Error("workout", $"Saving TCX to {dialog.FileName} failed: {error.Message}");
            Dialogs.Tell(this, "The TCX file could not be saved", error.Message);
        }
    }

    // MARK: Refreshing

    private void SetKm(bool km)
    {
        distanceKm = km;
        Settings.Set("distanceUnitKm", km);
        Refresh();
    }

    private ErgReadout Erg() => new(
        sensors.ErgAvailable, sensors.ErgEngaged, sensors.ErgTargetWatts, sensors.Plan == null, sensors.ErgOffsetWatts,
        sensors.ToggleErgEngaged, sensors.AdjustErgTarget,
        sensors.GearingActive ? sensors.Gear : null, sensors.ShiftGear);

    /// <summary>Repaints everything from the stores. Cheap enough to run on every packet.</summary>
    private void Refresh()
    {
        var s = sensors.Snapshot;
        var customizing = layout.Customizing && !transparent;

        // Keys
        workoutKey.Visibility = s.WorkoutActive ? Visibility.Collapsed : Visibility.Visible;
        stopKey.Visibility = s.WorkoutActive ? Visibility.Visible : Visibility.Collapsed;
        // Every device we own, not just one: with several connected the key lists them all.
        var names = sensors.Peripherals.Where(p => sensors.ConnectedIds.Contains(p.Address))
            .Select(p => p.DisplayName.Split(' ')[0]).ToArray();
        devicesKey.Title = names.Length > 0 ? $"Devices · {string.Join(", ", names)}"
            : sensors.Peripherals.Count == 0 ? "Devices" : $"Devices ({sensors.Peripherals.Count})";
        devicesKey.Tint = sensors.ConnectedIds.Count == 0 ? Theme.Cyan : Theme.Lime;
        customizeKey.Tint = layout.Customizing ? Theme.Magenta : null;
        resetKey.Visibility = layout.Customizing ? Visibility.Visible : Visibility.Collapsed;
        removedKey.Visibility = layout.Removed.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (layout.Removed.Length == 0) removedPopup.IsOpen = false;
        pushKey.Visibility = sensors.PendingPush != null ? Visibility.Visible : Visibility.Collapsed;
        // A finished FTP test is the best FTP there is for .zwo plans.
        if (s.FtpResult is FtpEstimate result && result.FtpWatts != copiedFtpResult)
        {
            copiedFtpResult = result.FtpWatts;
            Settings.Set(PlanLibrary.FtpKey, result.FtpWatts);
        }
#if PRO
        // Signed in on a new computer: the account's last FTP test, until one is set here.
        if (Settings.GetInt(PlanLibrary.FtpKey) == 0 && account.User?.Ftp is ApiFtp accountFtp) Settings.Set(PlanLibrary.FtpKey, accountFtp.Watts);
#endif
        // Everything that trains is hidden under the support ask; the account keys stay.
        var locked = AskingForSupport;
        devicesKey.Visibility = customizeKey.Visibility = overlayKey.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
        if (locked) workoutKey.Visibility = stopKey.Visibility = resetKey.Visibility = removedKey.Visibility = Visibility.Collapsed;
#if PRO
        extrasKey.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
        supportAsk.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
        if (locked && transparent) SetTransparent(false);
        extrasKey.Tint = extras.Any ? Theme.Violet : null;
        var emailName = account.Email.Split('@')[0];
        accountKey.Title = account.State == AccountState.SignedIn && emailName.Length > 0 ? $"Account · {emailName}" : "Account";
        accountKey.Tint = account.State == AccountState.SignedIn ? Theme.Lime : null;
#endif

        // Canvas
        canvasFill.Background = transparent ? null : Theme.Brush(Theme.Black, 0.55);
        canvasGrid.Background = transparent ? null : Theme.Grid(16, (layout.Customizing ? Theme.Magenta : Theme.Cyan).Opacity(0.14));
        canvasScanlines.Visibility = transparent ? Visibility.Hidden : Visibility.Visible;
        canvasBorder.BorderBrush = transparent ? null : layout.Customizing ? Theme.Brush(Theme.Magenta) : Theme.Brush(Theme.Ink, 0.22);

        // Telemetry panels
        var erg = Erg();
        var units = new DistanceUnits(distanceKm, SetKm);
        var sound = new StepSound(sensors.StepSound, () => sensors.StepSound = !sensors.StepSound);
        // SHOW only lasts while a plan is running: a plan that ends or changes starts hidden again.
        if (!s.PlanActive || s.PlanFinished) peekingClock = false;
        // Deferred: a release can arrive while this very pass is rebuilding the chip.
        var peek = new ClockPeek(peekingClock, held =>
        {
            if (held == peekingClock) return;
            peekingClock = held;
            Dispatcher.BeginInvoke(() => Refresh());
        });
        var clock = new ManualClock(() => sensors.ToggleManualClock());
        var minimized = new List<(PanelId, PanelContent)>();
        var anyPanel = false;
        foreach (var id in PanelIds.All)
        {
            var content = PanelContents.Content(id, s, erg, units, sound, peek, clock);
            if (content == null)
            {
                if (telemetry.Remove(id, out var gone)) panelLayer.Children.Remove(gone.Panel);
                continue;
            }
            anyPanel = true;
            // Removed: off the canvas and out of the minimized bar.
            if (layout.IsRemoved(id))
            {
                if (telemetry.Remove(id, out var removed)) panelLayer.Children.Remove(removed.Panel);
                continue;
            }
            if (layout[id].Minimized)
            {
                minimized.Add((id, content));
                if (telemetry.Remove(id, out var hidden)) panelLayer.Children.Remove(hidden.Panel);
                continue;
            }
            var config = new PanelConfig(content.Title, id.Glyph(), id.Tint())
            {
                FixedSize = true,
                Minimizable = true,
                Removable = true,
                Toggle = content.Toggle,
                Nudge = content.Nudge,
                Segments = content.Segments,
                Peek = content.Peek,
                Sections = content.Sections,
            };
            if (!telemetry.TryGetValue(id, out var entry))
            {
                var readout = new PanelReadout();
                var panelId = id;
                var panel = new MovablePanel(config, () => layout[panelId], value => { layout[panelId] = value; Refresh(); }, readout,
                    onRemove: () => { layout.Remove(panelId); Refresh(); });
                entry = (panel, readout);
                telemetry[id] = entry;
                panelLayer.Children.Add(panel);
                panel.Layout(new Size(panelLayer.ActualWidth, panelLayer.ActualHeight));
            }
            entry.Panel.Update(config, customizing);
            entry.Readout.Update(content, id.Tint());
        }

        // Not mid-drag: rebuilding would drop the chip being dragged.
        if (chipGhost == null) BuildChips(minimized, customizing);

#if PRO
        // Extras
        foreach (var id in ExtraPanels.All)
        {
            if (!extras.Contains(id))
            {
                if (extraPanels.Remove(id, out var gone))
                {
                    gone.Close();
                    panelLayer.Children.Remove(gone.Panel);
                }
                continue;
            }
            anyPanel = true;
            if (!extraPanels.TryGetValue(id, out var extra))
            {
                var extraId = id;
                void Close()
                {
                    extras.Toggle(extraId);
                    Refresh();
                }
                extra = id switch
                {
                    ExtraPanelId.Whiteboard => new WhiteboardPanel(Close),
                    ExtraPanelId.Countdown => new RaceCountdownPanel(raceCountdown, Close),
                    ExtraPanelId.WebPage => new WebPagePanel(webPage, Close),
                    ExtraPanelId.Stopwatch => new StopwatchPanel(Close),
                    ExtraPanelId.Landscape => new LandscapePanel(sensors, () => distanceKm, landscapeGeometry, Close),
                    _ => new TerritoryPanel(sensors, account, territoryGeometry, Close),
                };
                extraPanels[id] = extra;
                panelLayer.Children.Add(extra.Panel);
                extra.Panel.Layout(new Size(panelLayer.ActualWidth, panelLayer.ActualHeight));
            }
            extra.Refresh(customizing);
        }
#endif

        emptyState.Visibility = !transparent && !anyPanel ? Visibility.Visible : Visibility.Collapsed;

        // A ramp test is over: show the FTP and offer to end the workout there. After this
        // turn of the dispatcher, so the dialog does not open inside a repaint.
        if (sensors.FtpPrompt is FtpEstimate prompt && !ftpPromptOpen)
        {
            ftpPromptOpen = true;
            SetTransparent(false);
            Dispatcher.BeginInvoke(() =>
            {
                var stop = FtpResult.Show(this, prompt);
                ftpPromptOpen = false;
                if (stop && sensors.Snapshot.WorkoutActive) sensors.StopWorkout();
                else sensors.DismissFtpPrompt();
            });
        }

        // A workout just ended: ask right away whether to push or trash it. The Push key
        // lives in the control row, which the overlay hides.
        var hasPending = sensors.PendingPush != null;
        if (hasPending && !hadPendingPush)
        {
#if PRO
            // An FTP test's result goes on the account straight away, push or trash.
            if (account.State == AccountState.SignedIn && sensors.PendingPush?.FtpEstimate() is FtpEstimate ftp) account.SaveFtp(ftp);
#endif
            SetTransparent(false);
            Dispatcher.BeginInvoke(() => { if (sensors.PendingPush != null) Open(pushPopup); });
        }
        if (!hasPending && pushPopup.IsOpen) pushPopup.IsOpen = false;
        hadPendingPush = hasPending;

        foreach (var (popup, _, _) in popups) if (popup.IsOpen) RefreshPopup(popup);
    }

    private void LayoutPanels()
    {
        var size = new Size(panelLayer.ActualWidth, panelLayer.ActualHeight);
        foreach (var child in panelLayer.Children.OfType<MovablePanel>()) child.Layout(size);
        foreach (var chip in chipLayer.Children.OfType<MinimizedChip>())
        {
            if (chip != chipGhost && layout[chip.Id] is { ChipX: double x, ChipY: double y }) PlaceChip(chip, x, y);
        }
    }

    // MARK: Minimized chips

    /// <summary>Minimized chips: in the bar along the bottom, or where they were dragged on the canvas.</summary>
    private void BuildChips(List<(PanelId, PanelContent)> minimized, bool customizing)
    {
        minimizedBar.Children.Clear();
        chipLayer.Children.Clear();
        foreach (var (id, content) in minimized)
        {
            var panelId = id;
            var chip = new MinimizedChip(id, content, customizing, () =>
            {
                layout[panelId] = layout[panelId].Restored();
                Refresh();
            }, () =>
            {
                layout.Remove(panelId);
                Refresh();
            });
            if (layout[id] is { ChipX: double x, ChipY: double y })
            {
                chipLayer.Children.Add(chip);
                PlaceChip(chip, x, y);
            }
            else
            {
                minimizedBar.Children.Add(chip);
            }
        }
    }

    /// <summary>Centres a chip on a normalised point of the canvas.</summary>
    private void PlaceChip(MinimizedChip chip, double x, double y) =>
        CenterChip(chip, new Point(x * canvasArea.ActualWidth, y * canvasArea.ActualHeight));

    private static void CenterChip(MinimizedChip chip, Point center)
    {
        chip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(chip, center.X - chip.DesiredSize.Width / 2);
        Canvas.SetTop(chip, center.Y - chip.DesiredSize.Height / 2);
    }

    private static MinimizedChip? ChipAt(object source)
    {
        var node = source as DependencyObject;
        while (node != null)
        {
            if (node is MinimizedChip chip) return chip;
            node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    private void OnChipPress(object sender, MouseButtonEventArgs e)
    {
        if (!layout.Customizing || transparent || ChipAt(e.OriginalSource) is not MinimizedChip chip) return;
        chipPress = (chip.Id, chip.Content, e.GetPosition(canvasArea));
    }

    private void OnChipDrag(object sender, MouseEventArgs e)
    {
        if (chipPress is not { } press || e.LeftButton != MouseButtonState.Pressed) return;
        var at = e.GetPosition(canvasArea);
        if (chipGhost == null)
        {
            if ((at - press.Start).Length < ChipDragThreshold) return;
            chipGhost = new MinimizedChip(press.Id, press.Content, restorable: false, onRestore: () => { }) { IsHitTestVisible = false };
            chipLayer.Children.Add(chipGhost);
            foreach (var chip in minimizedBar.Children.OfType<MinimizedChip>().Concat(chipLayer.Children.OfType<MinimizedChip>()))
            {
                if (chip != chipGhost && chip.Id == press.Id) chip.Opacity = 0.35;
            }
            canvasArea.CaptureMouse();
        }
        CenterChip(chipGhost, at);
    }

    private void OnChipDrop(object sender, MouseButtonEventArgs e)
    {
        if (chipGhost == null || chipPress is not { } press)
        {
            chipPress = null;
            return;
        }
        e.Handled = true;
        var at = e.GetPosition(canvasArea);
        EndChipDrag();
        var state = layout[press.Id];
        layout[press.Id] = at.Y > canvasArea.ActualHeight - BarDropHeight
            ? state with { ChipX = null, ChipY = null }
            : state with
            {
                ChipX = Math.Clamp(at.X / canvasArea.ActualWidth, 0.03, 0.97),
                ChipY = Math.Clamp(at.Y / canvasArea.ActualHeight, 0.03, 0.97),
            };
        Refresh();
    }

    private void EndChipDrag()
    {
        var ghost = chipGhost;
        chipGhost = null;
        chipPress = null;
        if (ghost != null) chipLayer.Children.Remove(ghost);
        if (canvasArea.IsMouseCaptured) canvasArea.ReleaseMouseCapture();
    }

    // MARK: Overlay

    private void SetTransparent(bool on)
    {
        if (transparent == on) return;
        transparent = on;
        foreach (var (popup, _, _) in popups) popup.IsOpen = false;
        var chrome = on ? Visibility.Hidden : Visibility.Visible;
        titleRow.Visibility = chrome;
        controls.Visibility = chrome;
        backdrop.Visibility = chrome;
        opaqueButton.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        Topmost = on;
#if PRO
        Usage.Overlay(on);
#endif
        WindowChrome.SetWindowChrome(this, Chrome(normal: !on));
        // Out of the overlay, in front of whatever else is open.
        if (!on) Activate();
        SessionLog.Shared.Info("app", on ? "Overlay on" : "Overlay off");
        Refresh();
    }

    // MARK: Keys

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        if (ctrl && e.Key == System.Windows.Input.Key.T && (transparent || !AskingForSupport)) { SetTransparent(!transparent); e.Handled = true; return; }
        if (e.Key == System.Windows.Input.Key.Escape && transparent) { SetTransparent(false); e.Handled = true; return; }
        if (ctrl && e.Key == System.Windows.Input.Key.D && !transparent && !AskingForSupport) { Open(devicesPopup); e.Handled = true; return; }
        if (ctrl && e.Key == System.Windows.Input.Key.Q) { Close(); e.Handled = true; return; }
        // − and = shift gears on a geared ride.
        if (Keyboard.Modifiers == ModifierKeys.None && !TypingHasFocus() && sensors.GearingActive
            && e.Key is System.Windows.Input.Key.OemMinus or System.Windows.Input.Key.Subtract or System.Windows.Input.Key.OemPlus or System.Windows.Input.Key.Add)
        {
            sensors.ShiftGear(e.Key is System.Windows.Input.Key.OemMinus or System.Windows.Input.Key.Subtract ? -1 : 1);
            e.Handled = true;
            return;
        }
#if PRO
        if (!TypingHasFocus() && extraPanels.GetValueOrDefault(ExtraPanelId.Territory) is TerritoryPanel territory && territory.HandleKey(e.Key, true))
        {
            e.Handled = true;
        }
#endif
    }

    private void OnKeyUp(object sender, KeyEventArgs e)
    {
#if PRO
        if (extraPanels.GetValueOrDefault(ExtraPanelId.Territory) is TerritoryPanel territory && territory.HandleKey(e.Key, false)) e.Handled = true;
#endif
    }

    private static bool TypingHasFocus() => Keyboard.FocusedElement is TextBox or DatePicker or InkCanvas
        || (Keyboard.FocusedElement as DependencyObject)?.GetType().Name.Contains("DatePicker") == true;

    // MARK: Quitting

    /// <summary>The finished workout still waiting to leave the app: not yet sent, through the account or the webhook.</summary>
    private bool HasUnpushedWorkout()
    {
        if (sensors.PendingPush is not WorkoutRecording recording) return false;
#if PRO
        if (account.State != AccountState.SignedIn) return true;
        return account.Job?.WorkoutId != recording.Payload().WorkoutId;
#else
        return true;
#endif
    }

    /// <summary>
    /// Every quit route asks here first. A running or unpushed workout gets a choice: push it
    /// (which cancels the quit and opens the Push popover), quit anyway, or cancel.
    /// </summary>
    private bool ConfirmQuit()
    {
        var running = sensors.Snapshot.WorkoutActive;
        if (!running && !HasUnpushedWorkout()) return true;
        var choice = Dialogs.Ask(this,
            running ? "A workout is still running" : "This workout hasn't been pushed",
            running ? "Stop it and push it before quitting? Quitting now discards it." : "Push it before quitting? Quitting now discards it.",
            new[] { running ? "Stop & Push…" : "Push…", "Quit Without Pushing", "Cancel" },
            new[] { Theme.Lime }, accent: Theme.Amber);
        switch (choice)
        {
            case 0:
                if (running) sensors.StopWorkout();
                SetTransparent(false);
                if (sensors.PendingPush != null) Dispatcher.BeginInvoke(() => Open(pushPopup));
                return false;
            case 1:
                SessionLog.Shared.Info("app", running ? "Quit during a workout without pushing it" : "Quit without pushing the finished workout");
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Quit funnels through here so every route — the Quit key, Ctrl+Q, the close key, Alt+F4 —
    /// stops ERG and drops the Bluetooth links before the process goes away.
    /// </summary>
    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (teardownDone) return;
        e.Cancel = true;
        if (!quitConfirmed)
        {
            if (!ConfirmQuit()) return;
            quitConfirmed = true;
        }
        if (sensors.NeedsQuitTeardown) await sensors.QuitTeardown();
        else sensors.Shutdown();
#if PRO
        foreach (var extra in extraPanels.Values) extra.Close();
#endif
        teardownDone = true;
        Application.Current.Shutdown();
    }
}

static class ElementExtensions
{
    public static TextBlock Faint(this TextBlock text)
    {
        text.Foreground = Theme.InkFaint;
        return text;
    }

    public static ChromeButton Spaced(this ChromeButton key)
    {
        key.Margin = new Thickness(0, 0, 8, 8);
        return key;
    }
}
