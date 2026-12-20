using System;
using System.Windows;
using System.Windows.Media;

namespace Amplifier.Windows;

/// Drawn in a region excluded from the composition browser, never over its pixels.
/// Input stays non-client input: Windows owns clicks, system commands and Snap.
internal sealed class CaptionButtons(Window window) : FrameworkElement
{
    internal Rect Bounds { get; set; }
    internal int Hot { get; set; }
    internal bool Pressed { get; set; }
    internal bool Dark { get; set; }
    internal Color BackgroundColor { get; set; } = Color.FromRgb(243, 243, 243);
    internal int Hit(Point point)
    {
        if (Bounds.IsEmpty || Bounds.Width <= 0 || point.X < Bounds.Left || point.X >= Bounds.Right
            || point.Y < Bounds.Top || point.Y >= Bounds.Bottom) return 0;
        return Math.Clamp((int)((point.X - Bounds.Left) / (Bounds.Width / 3)), 0, 2) switch { 0 => 8, 1 => 9, _ => 20 };
    }
    protected override void OnRender(DrawingContext dc)
    {
        if (Bounds.IsEmpty || Bounds.Width <= 0) return;
        var background = BackgroundColor;
        var foreground = Dark ? Colors.White : Colors.Black;
        var width = Bounds.Width / 3;
        for (var i = 0; i < 3; i++)
        {
            var hit = i == 0 ? 8 : i == 1 ? 9 : 20;
            var rect = new Rect(Bounds.Left + i * width, Bounds.Top, width, Bounds.Height);
            var hot = Hot == hit;
            dc.DrawRectangle(new SolidColorBrush(hot
                ? hit == 20 ? (Pressed ? Color.FromRgb(168, 36, 24) : Color.FromRgb(196, 43, 28))
                    : Dark ? (Pressed ? Color.FromRgb(70, 70, 70) : Color.FromRgb(57, 57, 57))
                           : (Pressed ? Color.FromRgb(210, 210, 210) : Color.FromRgb(228, 228, 228))
                : background), null, rect);
            var ink = new SolidColorBrush(hot && hit == 20 ? Colors.White : foreground) { Opacity = window.IsActive || hot ? 1 : .55 };
            var dpi = VisualTreeHelper.GetDpi(this);
            var halfX = .5 / dpi.DpiScaleX; var halfY = .5 / dpi.DpiScaleY;
            var pen = new Pen(ink, 1 / dpi.DpiScaleX);
            var x = Math.Round((rect.Left + (rect.Width - 10) / 2) * dpi.DpiScaleX) / dpi.DpiScaleX + halfX;
            var y = Math.Round((rect.Top + (rect.Height - 10) / 2) * dpi.DpiScaleY) / dpi.DpiScaleY + halfY;
            // Snap STROKE EDGES, not centers: integer-center guidelines spread a
            // one-pixel stroke across two rows, halving its resting contrast.
            var guidelines = new GuidelineSet(
                new[] { x - halfX, x + halfX, x + 2 - halfX, x + 2 + halfX, x + 8 - halfX, x + 8 + halfX, x + 10 - halfX, x + 10 + halfX },
                new[] { y - halfY, y + halfY, y + 2 - halfY, y + 2 + halfY, y + 5 - halfY, y + 5 + halfY, y + 8 - halfY, y + 8 + halfY, y + 10 - halfY, y + 10 + halfY });
            dc.PushGuidelineSet(guidelines);
            if (i == 0) dc.DrawLine(pen, new Point(x, y + 5), new Point(x + 10, y + 5));
            else if (i == 2)
            {
                dc.DrawLine(pen, new Point(x, y), new Point(x + 10, y + 10));
                dc.DrawLine(pen, new Point(x + 10, y), new Point(x, y + 10));
            }
            else if (window.WindowState == WindowState.Maximized)
            {
                dc.DrawLine(pen, new Point(x + 2, y + 2), new Point(x + 2, y));
                dc.DrawLine(pen, new Point(x + 2, y), new Point(x + 10, y));
                dc.DrawLine(pen, new Point(x + 10, y), new Point(x + 10, y + 8));
                dc.DrawLine(pen, new Point(x + 10, y + 8), new Point(x + 8, y + 8));
                dc.DrawRectangle(null, pen, new Rect(x, y + 2, 8, 8));
            }
            else dc.DrawRectangle(null, pen, new Rect(x, y, 10, 10));
            dc.Pop();
        }
    }
}