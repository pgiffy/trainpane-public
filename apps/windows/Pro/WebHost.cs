using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Trainpane;

/// <summary>The one WebView2 profile every web view shares, kept in the local app data folder rather than next to the exe.</summary>
static class WebViews
{
    private static Task<CoreWebView2Environment>? environment;

    public static Task<CoreWebView2Environment> Environment =>
        environment ??= CoreWebView2Environment.CreateAsync(null, AppPaths.WebView);

    /// <summary>The installed WebView2 runtime, or null when there is none.</summary>
    public static string? RuntimeVersion
    {
        get
        {
            try { return CoreWebView2Environment.GetAvailableBrowserVersionString(); }
            catch { return null; }
        }
    }

    public static async Task<CoreWebView2> Initialize(WebView2 view)
    {
        Directory.CreateDirectory(AppPaths.WebView);
        await view.EnsureCoreWebView2Async(await Environment);
        return view.CoreWebView2;
    }
}

/// <summary>
/// A WebView2 kept over a placeholder in a panel. The main window is a layered
/// (see-through) window, which cannot show a WebView2's own window, so the view lives in a
/// small borderless window owned by it and follows the placeholder's place on screen —
/// through moves, resizes, scaling and overlay mode.
/// </summary>
sealed class HostedWebView
{
    public readonly WebView2 View = new() { DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 8, 4, 26) };
    private readonly FrameworkElement placeholder;
    private readonly Window host;
    private bool wanted = true;
    private bool closed;
    private bool shown;
    private RECT last;

    public HostedWebView(FrameworkElement placeholder)
    {
        this.placeholder = placeholder;
        host = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Background = new SolidColorBrush(Theme.Void),
            Content = View,
            Width = 1,
            Height = 1,
            Left = -10000,
            Top = -10000,
        };
        placeholder.Loaded += (_, _) => Attach();
        placeholder.Unloaded += (_, _) => Hide();
        if (placeholder.IsLoaded) Attach();
    }

    public Task<CoreWebView2> Ready() => WebViews.Initialize(View);

    /// <summary>False hides the view while the panel wants its own pixels shown, e.g. while customizing.</summary>
    public bool Wanted
    {
        set
        {
            wanted = value;
            Sync();
        }
    }

    private void Attach()
    {
        if (closed) return;
        if (Window.GetWindow(placeholder) is Window owner && host.Owner != owner)
        {
            host.Owner = owner;
            owner.StateChanged += (_, _) => Sync();
        }
        CompositionTargetRendering(true);
        Sync();
    }

    private bool rendering;

    private void CompositionTargetRendering(bool on)
    {
        if (on == rendering) return;
        rendering = on;
        if (on) CompositionTarget.Rendering += OnRendering;
        else CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e) => Sync();

    /// <summary>Puts the view exactly over the placeholder, in device pixels, or hides it.</summary>
    private void Sync()
    {
        if (closed) return;
        var owner = host.Owner;
        var visible = wanted && owner != null && owner.IsVisible && owner.WindowState != WindowState.Minimized
            && placeholder.IsVisible && PresentationSource.FromVisual(placeholder) != null
            && placeholder.ActualWidth > 1 && placeholder.ActualHeight > 1;
        if (!visible)
        {
            Hide();
            return;
        }
        Point topLeft, bottomRight;
        try
        {
            topLeft = placeholder.PointToScreen(new Point(0, 0));
            bottomRight = placeholder.PointToScreen(new Point(placeholder.ActualWidth, placeholder.ActualHeight));
        }
        catch (InvalidOperationException)
        {
            Hide();
            return;
        }
        var rect = new RECT
        {
            Left = (int)Math.Round(Math.Min(topLeft.X, bottomRight.X)),
            Top = (int)Math.Round(Math.Min(topLeft.Y, bottomRight.Y)),
            Right = (int)Math.Round(Math.Max(topLeft.X, bottomRight.X)),
            Bottom = (int)Math.Round(Math.Max(topLeft.Y, bottomRight.Y)),
        };
        if (!shown)
        {
            host.Show();
            shown = true;
            last = default;
        }
        if (rect.Equals(last)) return;
        last = rect;
        var handle = new WindowInteropHelper(host).Handle;
        SetWindowPos(handle, IntPtr.Zero, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top,
            SwpNoActivate | SwpNoZOrder | SwpShowWindow);
    }

    private void Hide()
    {
        if (!shown) return;
        shown = false;
        host.Hide();
    }

    public void Close()
    {
        if (closed) return;
        closed = true;
        CompositionTargetRendering(false);
        try { View.Dispose(); } catch { }
        host.Close();
    }

    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
