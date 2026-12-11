using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using uniffi.trainpane;
using Velopack;

namespace Trainpane;

static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // First, before anything else: the installer and updater run the app with their own
        // arguments while installing, updating and uninstalling, and this answers them.
        VelopackApp.Build().Run();
        // Kept apart from Run, so a type that fails to load while the app's code is compiled
        // is still reported by the self-test rather than crashing before it.
        if (Array.IndexOf(args, "--self-test") >= 0)
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) => WriteSelfTestFailure(e.ExceptionObject?.ToString() ?? "unknown");
            return SelfTest();
        }
        return Run();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Run()
    {
        SessionLog.Shared.Start();
#if PRO
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception error) CrashReporter.Record(error, "unhandled");
        };
#endif
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            SessionLog.Shared.Error("app", $"Unobserved task failure: {e.Exception.GetBaseException().Message}");
            e.SetObserved();
        };

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
#if PRO
        app.DispatcherUnhandledException += (_, e) =>
        {
            // Recorded for the next launch to offer sending; the app goes down, as the macOS one does.
            CrashReporter.Record(e.Exception, "dispatcher");
        };
#endif
        var window = new MainWindow();
#if PRO
        Updates.CheckInBackground();
#endif
        var code = app.Run(window);
#if PRO
        Usage.Quitting();
        Updates.ApplyOnExit();
#endif
        return code;
    }

    /// <summary>
    /// What the release build runs once in CI: the bundled core loads and answers, and the
    /// embedded resources are present. Exit code 0 when all is well.
    /// </summary>
    private static int SelfTest()
    {
        try
        {
            if (TrainpaneMethods.FormatClock(3725) != "1:02:05") return 2;
            using var plan = WorkoutPlan.FromJson("{\"version\":1,\"name\":\"T\",\"sport\":\"bike\",\"steps\":[{\"seconds\":60,\"watts\":100}]}", null);
            if (Math.Abs(plan.TotalDuration() - 60) > 0.001) return 3;
            var assembly = Assembly.GetExecutingAssembly();
#if PRO
            var resources = new[] { "Trainpane.ico", "ConnectWithStrava.png", "landscape/index.html", "landscape/landscape-bridge.js" };
#else
            var resources = new[] { "Trainpane.ico", "ConnectWithStrava.png" };
#endif
            foreach (var name in resources)
            {
                if (assembly.GetManifestResourceStream(name) == null) return 4;
            }
            return 0;
        }
        catch (Exception error)
        {
            WriteSelfTestFailure(error.ToString());
            return 1;
        }
    }

    private static void WriteSelfTestFailure(string text)
    {
        try
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "trainpane-self-test.txt"), text);
        }
        catch (Exception)
        {
            // Nothing more to do; the exit code still says it failed.
        }
    }
}

static class AppIcon
{
    private static ImageSource? image;

    /// <summary>The window icon, from the same .ico the exe carries.</summary>
    public static ImageSource? Image
    {
        get
        {
            if (image != null) return image;
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Trainpane.ico");
            if (stream == null) return null;
            var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            image = System.Linq.Enumerable.MaxBy(decoder.Frames, frame => frame.PixelWidth);
            image?.Freeze();
            return image;
        }
    }
}
