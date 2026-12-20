using Amplifier.Core;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace Amplifier.Windows;

/// Real Windows caption controls and non-client hit testing over the shared web header.
internal sealed class WorkspaceChrome : IDisposable
{
    private readonly Window window;
    private readonly Action computers;
    private readonly Action commands;
    private readonly FrameworkElement browserRegion;
    private readonly FrameworkElement root;
    private readonly CaptionButtons captions;
    private HwndSource? source;
    private IReadOnlyList<WindowRect> dragRegions = Array.Empty<WindowRect>();
    private double scale = 1;
    private bool fullScreen;
    private WindowState restoredState;
    private int pressedCaption;
    public bool Integrated { get; private set; }
    public bool FullScreen => fullScreen;
    internal WindowState RestoredWindowState => fullScreen ? restoredState : window.WindowState;
    public event Action? Changed;

    public WorkspaceChrome(Window window, FrameworkElement root, FrameworkElement browserRegion, CaptionButtons captions, Action computers, Action commands)
    {
        this.window = window; this.computers = computers; this.commands = commands;
        this.root = root; this.browserRegion = browserRegion; this.captions = captions;
        window.SourceInitialized += Initialized;
        window.SizeChanged += GeometryChanged;
        window.StateChanged += GeometryChanged;
        browserRegion.SizeChanged += GeometryChanged;
        window.DpiChanged += GeometryChanged;
        window.Activated += GeometryChanged; window.Deactivated += GeometryChanged;
    }
    private void Initialized(object? sender, EventArgs args)
    {
        var handle = new WindowInteropHelper(window).Handle;
        source = HwndSource.FromHwnd(handle); source?.AddHook(HitTest);
        var menu = GetSystemMenu(handle, false);
        AppendMenu(menu, 0x800, 0, null);
        AppendMenu(menu, 0, 0x1E00, "Computers…\tCtrl+Shift+M");
        AppendMenu(menu, 0, 0x1E10, "Amplifier menu…\tF10");
        Changed?.Invoke();
    }
    private void GeometryChanged(object? sender, EventArgs args) { UpdateCaptions(); Changed?.Invoke(); }

    private Rect CaptionBounds()
    {
        if (!Integrated || fullScreen) return Rect.Empty;
        var dpi = VisualTreeHelper.GetDpi(window);
        // The standard Windows 11 target is 46 x 36 DIP. Use DWM's measured
        // width when available, never page DPR or the browser zoom.
        var handle = new WindowInteropHelper(window).Handle;
        var width = DwmGetWindowAttribute(handle, 5, out var buttons, Marshal.SizeOf<NativeRect>()) == 0 && buttons.Right > buttons.Left
            ? Math.Max(138, (buttons.Right - buttons.Left) / dpi.DpiScaleX) : 138;
        var border = window.WindowState == WindowState.Maximized ? 0 : SystemParameters.WindowResizeBorderThickness.Right;
        width = Math.Ceiling(width * dpi.DpiScaleX / 3) * 3 / dpi.DpiScaleX;
        return new Rect(Math.Max(0, browserRegion.ActualWidth - width - border), 0, width, 36);
    }
    private void UpdateCaptions()
    {
        // A maximized Win32 window includes an invisible resize frame beyond
        // the work area. Inset the WHOLE content root, not just the glyphs.
        // Measure physical overhang on this monitor; rounding system DIPs loses
        // a pixel at fractional DPI. Normal/fullscreen/native chrome need none.
        var margin = new Thickness();
        var handle = new WindowInteropHelper(window).Handle;
        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (Integrated && !fullScreen && window.WindowState == WindowState.Maximized
            && GetWindowRect(handle, out var bounds) && GetMonitorInfo(MonitorFromWindow(handle, 2), ref monitor))
        {
            var dpi = VisualTreeHelper.GetDpi(window);
            margin = new Thickness(Math.Max(0, monitor.Work.Left - bounds.Left) / dpi.DpiScaleX,
                Math.Max(0, monitor.Work.Top - bounds.Top) / dpi.DpiScaleY,
                Math.Max(0, bounds.Right - monitor.Work.Right) / dpi.DpiScaleX,
                Math.Max(0, bounds.Bottom - monitor.Work.Bottom) / dpi.DpiScaleY);
        }
        if (root.Margin != margin) root.Margin = margin;
        captions.Bounds = CaptionBounds();
        captions.Visibility = captions.Bounds.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
        // WebView2CompositionControl obeys the WPF clip. No browser pixels
        // occupy the caption strip; the vector controls own this region.
        browserRegion.Clip = captions.Bounds.IsEmpty ? null : new CombinedGeometry(GeometryCombineMode.Exclude,
            new RectangleGeometry(new Rect(0, 0, Math.Max(0, browserRegion.ActualWidth), Math.Max(0, browserRegion.ActualHeight))),
            new RectangleGeometry(captions.Bounds));
        captions.InvalidateVisual();
    }

    public WindowRect? UsableTitleArea(FrameworkElement view, double zoom)
    {
        if (fullScreen || zoom <= 0 || !double.IsFinite(zoom) || !view.IsLoaded) return null;
        // Offer the same region even before the first layout selects integration.
        var dpi = VisualTreeHelper.GetDpi(window);
        var handle = new WindowInteropHelper(window).Handle;
        var captionWidth = handle != 0 && DwmGetWindowAttribute(handle, 5, out var buttons, Marshal.SizeOf<NativeRect>()) == 0 && buttons.Right > buttons.Left
            ? Math.Max(138, (buttons.Right - buttons.Left) / dpi.DpiScaleX) : 138;
        captionWidth = Math.Ceiling(captionWidth * dpi.DpiScaleX / 3) * 3 / dpi.DpiScaleX;
        var border = window.WindowState == WindowState.Maximized ? 0 : SystemParameters.WindowResizeBorderThickness.Right;
        return WindowPresentation.TitleArea(view.ActualWidth, view.ActualHeight, captionWidth + border, zoom, fullScreen);
    }

    public void Accept(WindowPresentationMessage layout, double zoom, bool overlay)
    {
        if (!layout.CurrentViewport) { AwaitLayout(); return; }
        dragRegions = layout.DragRegions; scale = zoom;
        if (layout.Background is { } rgb)
        {
            var color = (Color)ColorConverter.ConvertFromString(rgb);
            window.Background = new SolidColorBrush(color);
            var dark = color.R * .2126 + color.G * .7152 + color.B * .0722 < 128 ? 1 : 0;
            captions.Dark = dark != 0; captions.BackgroundColor = color; captions.InvalidateVisual();
            DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, 20, ref dark, sizeof(int));
        }
        if (Integrated == overlay || fullScreen) return;
        Integrated = overlay;
        WindowChrome.SetWindowChrome(window, overlay ? new WindowChrome {
            CaptionHeight = 0, ResizeBorderThickness = SystemParameters.WindowResizeBorderThickness,
            GlassFrameThickness = new Thickness(0, Math.Max(36, SystemParameters.CaptionHeight), 0, 0),
            CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = true
        } : null);
        // HwndSource calls the newest hook first. WindowChrome installs its
        // blanket non-client hit test above ours, so restore the bounded web
        // regions ahead of it; unhandled borders still fall through to WPF.
        source?.RemoveHook(HitTest); source?.AddHook(HitTest);
        UpdateCaptions();
        Changed?.Invoke();
    }
    public void AwaitLayout() => dragRegions = Array.Empty<WindowRect>();
    internal void StartupTheme(bool dark)
    {
        window.Background = new SolidColorBrush(dark ? Color.FromRgb(32, 32, 32) : Color.FromRgb(250, 250, 250));
        var value = dark ? 1 : 0;
        DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, 20, ref value, sizeof(int));
    }
    public void Reset()
    {
        CancelCaptionPress();
        dragRegions = Array.Empty<WindowRect>();
        if (!Integrated) return;
        Integrated = false; WindowChrome.SetWindowChrome(window, null); UpdateCaptions(); Changed?.Invoke();
    }
    public void ToggleFullScreen()
    {
        Reset(); fullScreen = !fullScreen;
        if (fullScreen)
        {
            restoredState = window.WindowState;
            window.WindowState = WindowState.Normal;
            window.WindowStyle = WindowStyle.None; window.ResizeMode = ResizeMode.NoResize;
            window.WindowState = WindowState.Maximized;
        }
        else
        {
            window.WindowState = WindowState.Normal;
            window.WindowStyle = WindowStyle.SingleBorderWindow; window.ResizeMode = ResizeMode.CanResize;
            window.WindowState = restoredState;
        }
        Changed?.Invoke();
    }
    private nint HitTest(nint handle, int message, nint w, nint l, ref bool handled)
    {
        if (message == 0x1F || message == 0x6 && ((long)w & 0xFFFF) == 0)
            CancelCaptionPress(); // Cancel mode / deactivation releases only OUR capture.
        if (message == 0x215) ClearCaptionPress(); // Capture was stolen: never release its new owner.
        if (message == 0x47 && Integrated) // Native geometry has now settled.
            window.Dispatcher.BeginInvoke(() => { UpdateCaptions(); Changed?.Invoke(); });
        if (message == 0x112 && ((long)w & 0xFFF0) is 0x1E00 or 0x1E10)
        {
            handled = true;
            window.Dispatcher.BeginInvoke(((long)w & 0xFFF0) == 0x1E00 ? computers : commands);
            return 0;
        }
        if (Integrated && !fullScreen)
        {
            if (message == 0xA1 && (int)w is 8 or 9 or 20)
            {
                // DefWindowProc tracks a caption press in a modal native loop.
                // That loop cannot present WPF's pressed glyph/background. Own
                // this small press transaction, not hover/Snap or window state.
                pressedCaption = (int)w; captions.Hot = pressedCaption; captions.Pressed = true;
                SetCapture(handle);
                if (GetCapture() != handle) ClearCaptionPress();
                captions.InvalidateVisual(); handled = true; return 0;
            }
            if (pressedCaption != 0 && message is 0x200 or 0x202)
            {
                // Captured client input is tied to this message, not a later
                // global cursor position after it has moved or another app acts.
                var cursor = new CursorPoint { X = unchecked((short)(long)l), Y = unchecked((short)((long)l >> 16)) };
                var located = GetCapture() == handle && ClientToScreen(handle, ref cursor);
                var capturedPoint = browserRegion.PointFromScreen(new Point(cursor.X, cursor.Y));
                var hot = located ? captions.Hit(capturedPoint) : 0;
                captions.Hot = hot;
                captions.Pressed = hot == pressedCaption;
                if (message == 0x202)
                {
                    var clicked = hot == pressedCaption ? pressedCaption : 0;
                    CancelCaptionPress();
                    if (clicked != 0) window.Dispatcher.BeginInvoke(() => {
                        if (clicked == 8) SystemCommands.MinimizeWindow(window);
                        else if (clicked == 20) SystemCommands.CloseWindow(window);
                        else if (window.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(window);
                        else SystemCommands.MaximizeWindow(window);
                    });
                }
                captions.InvalidateVisual(); handled = true; return 0;
            }
            if (pressedCaption == 0 && message is 0xA0 or 0xA1 or 0xA2 or 0x2A2) // non-client move/down/up/leave
            {
                captions.Hot = message == 0x2A2 ? 0 : (int)w;
                captions.Pressed = message == 0xA1;
                captions.InvalidateVisual();
                if (message == 0xA0)
                {
                    var tracking = new MouseTracking { Size = Marshal.SizeOf<MouseTracking>(), Flags = 0x12, Window = handle };
                    TrackMouseEvent(ref tracking);
                }
            }
        }
        if (!Integrated || fullScreen || message != 0x84) return 0;
        var captionPoint = browserRegion.PointFromScreen(new Point(unchecked((short)(long)l), unchecked((short)((long)l >> 16))));
        var border = SystemParameters.WindowResizeBorderThickness;
        if (window.WindowState != WindowState.Maximized && (captionPoint.X < border.Left || captionPoint.Y < border.Top
            || captionPoint.X >= browserRegion.ActualWidth - border.Right || captionPoint.Y >= browserRegion.ActualHeight - border.Bottom)) return 0;
        if (captions.Hit(captionPoint) is var captionHit && captionHit != 0) { handled = true; return captionHit; }
        // DWM retains ownership of the real minimize/maximize/close controls,
        // including Windows 11 Snap on the maximize button.
        if (DwmDefWindowProc(handle, message, w, l, out var answer) && (int)answer is not (8 or 9 or 20))
        { handled = true; return answer; }
        var point = ((FrameworkElement)window.Content).PointFromScreen(new Point(unchecked((short)(long)l), unchecked((short)((long)l >> 16))));
        foreach (var rect in dragRegions)
            if (point.X >= rect.X * scale && point.Y >= rect.Y * scale
                && point.X < (rect.X + rect.Width) * scale && point.Y < (rect.Y + rect.Height) * scale)
            { handled = true; return 2; } // HTCAPTION: native move, double-click and system menu.
        return 0;
    }
    public void Dispose()
    {
        CancelCaptionPress();
        source?.RemoveHook(HitTest);
        window.SourceInitialized -= Initialized; window.SizeChanged -= GeometryChanged; window.StateChanged -= GeometryChanged;
        window.DpiChanged -= GeometryChanged; window.Activated -= GeometryChanged; window.Deactivated -= GeometryChanged;
        browserRegion.SizeChanged -= GeometryChanged;
    }
    private void CancelCaptionPress()
    {
        var pressed = pressedCaption != 0;
        ClearCaptionPress();
        if (!pressed) return;
        if (GetCapture() == new WindowInteropHelper(window).Handle) ReleaseCapture();
    }
    private void ClearCaptionPress()
    {
        pressedCaption = 0; captions.Pressed = false; captions.Hot = 0;
        captions.InvalidateVisual();
    }
    [StructLayout(LayoutKind.Sequential)] private struct MouseTracking { public int Size; public int Flags; public nint Window; public uint Hover; }
    [StructLayout(LayoutKind.Sequential)] private struct CursorPoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref CursorPoint point);
    [DllImport("user32.dll")] private static extern nint SetCapture(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetCapture();
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TrackMouseEvent(ref MouseTracking tracking);
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out NativeRect value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DwmDefWindowProc(nint hwnd, int message, nint w, nint l, out nint result);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint hwnd, out NativeRect value);
    [DllImport("user32.dll")] private static extern nint GetSystemMenu(nint hwnd, bool reset);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenu(nint menu, uint flags, nuint id, string? label);
}
