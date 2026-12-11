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
    private HwndSource? source;
    private IReadOnlyList<WindowRect> dragRegions = Array.Empty<WindowRect>();
    private double scale = 1;
    private bool fullScreen;
    private WindowState restoredState;
    public bool Integrated { get; private set; }
    public bool FullScreen => fullScreen;
    internal WindowState RestoredWindowState => fullScreen ? restoredState : window.WindowState;
    public event Action? Changed;

    public WorkspaceChrome(Window window, Action computers, Action commands)
    {
        this.window = window; this.computers = computers; this.commands = commands;
        window.SourceInitialized += Initialized;
        window.SizeChanged += GeometryChanged;
        window.StateChanged += GeometryChanged;
        window.DpiChanged += (_, _) => Changed?.Invoke();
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
    private void GeometryChanged(object? sender, EventArgs args) => Changed?.Invoke();

    public WindowRect? UsableTitleArea(FrameworkElement view, double zoom)
    {
        if (fullScreen || zoom <= 0 || !double.IsFinite(zoom) || !view.IsLoaded) return null;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0 || DwmGetWindowAttribute(handle, 5, out var buttons, Marshal.SizeOf<NativeRect>()) != 0
            || !GetWindowRect(handle, out var outer) || buttons.Right <= buttons.Left || buttons.Bottom <= buttons.Top) return null;
        var left = view.PointFromScreen(new Point(outer.Left + buttons.Left, outer.Top + buttons.Top));
        var dpi = VisualTreeHelper.GetDpi(window);
        var width = Math.Min(view.ActualWidth, left.X - 4) / zoom;
        var height = Math.Max(36, (buttons.Bottom - buttons.Top) / dpi.DpiScaleY) / zoom;
        if (width <= 0 || height <= 0 || height > 160 || height > view.ActualHeight / zoom) return null;
        return new(0, 0, width, height);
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
        Changed?.Invoke();
    }
    public void AwaitLayout() => dragRegions = Array.Empty<WindowRect>();
    public void Reset()
    {
        dragRegions = Array.Empty<WindowRect>();
        if (!Integrated) return;
        Integrated = false; WindowChrome.SetWindowChrome(window, null); Changed?.Invoke();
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
        if (message == 0x112 && ((long)w & 0xFFF0) is 0x1E00 or 0x1E10)
        {
            handled = true;
            window.Dispatcher.BeginInvoke(((long)w & 0xFFF0) == 0x1E00 ? computers : commands);
            return 0;
        }
        if (!Integrated || fullScreen || message != 0x84) return 0;
        // DWM retains ownership of the real minimize/maximize/close controls,
        // including Windows 11 Snap on the maximize button.
        if (DwmDefWindowProc(handle, message, w, l, out var answer)) { handled = true; return answer; }
        var point = ((FrameworkElement)window.Content).PointFromScreen(new Point(unchecked((short)(long)l), unchecked((short)((long)l >> 16))));
        var border = SystemParameters.WindowResizeBorderThickness;
        if (window.WindowState != WindowState.Maximized && (point.X < border.Left || point.Y < border.Top
            || point.X >= window.ActualWidth - border.Right || point.Y >= window.ActualHeight - border.Bottom)) return 0;
        foreach (var rect in dragRegions)
            if (point.X >= rect.X * scale && point.Y >= rect.Y * scale
                && point.X < (rect.X + rect.Width) * scale && point.Y < (rect.Y + rect.Height) * scale)
            { handled = true; return 2; } // HTCAPTION: native move, double-click and system menu.
        return 0;
    }
    public void Dispose()
    {
        source?.RemoveHook(HitTest);
        window.SourceInitialized -= Initialized; window.SizeChanged -= GeometryChanged; window.StateChanged -= GeometryChanged;
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out NativeRect value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DwmDefWindowProc(nint hwnd, int message, nint w, nint l, out nint result);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint hwnd, out NativeRect value);
    [DllImport("user32.dll")] private static extern nint GetSystemMenu(nint hwnd, bool reset);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenu(nint menu, uint flags, nuint id, string? label);
}
