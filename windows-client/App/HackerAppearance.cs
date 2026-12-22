using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using LoreVpn.Core;

namespace LoreVpn.App;

internal static class HackerAppearance
{
    private static string PathFor(string name) => Path.Combine(Settings.Data, name);
    private static string? Read(string name)
    {
        try { return File.Exists(PathFor(name)) ? File.ReadAllText(PathFor(name)).Trim() : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
    private static void Write(string name, string value)
    {
        try { Directory.CreateDirectory(Settings.Data); File.WriteAllText(PathFor(name), value); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    public static Color? LoadAccent() => Color.TryParse(Read("accent") ?? "", out var color) ? color : null;
    public static void SaveAccent(Color? color) => Write("accent", color is { } c ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : "");
    private static bool motion = Read("motion") != "off";
    public static bool Motion => motion;
    public static void SaveMotion(bool enabled) { motion = enabled; Write("motion", enabled ? "on" : "off"); }
}

internal sealed class AccentWheel : Control
{
    public event Action<Color>? Picked;
    private double hue = 150;
    private double saturation = 1;
    private double value = 1;
    public void Select(Color color)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
        value = Math.Max(r, Math.Max(g, b));
        var delta = value - Math.Min(r, Math.Min(g, b));
        saturation = value == 0 ? 0 : delta / value;
        hue = delta == 0 ? 0 : 60 * (value == r ? (g-b)/delta : value == g ? (b-r)/delta+2 : (r-g)/delta+4);
        hue = (hue+360)%360;
        InvalidateVisual();
    }
    private static Color Hue(double h, double s, double v = 1)
    {
        h = (h % 360 + 360) % 360;
        var x = 1 - Math.Abs(h / 60 % 2 - 1);
        (double r, double g, double b) = h switch
        {
            < 60 => (1d, x, 0d), < 120 => (x, 1d, 0d), < 180 => (0d, 1d, x),
            < 240 => (0d, x, 1d), < 300 => (x, 0d, 1d), _ => (1d, 0d, x)
        };
        return Color.FromRgb((byte)(255 * v * (1-s+s*r)), (byte)(255 * v * (1-s+s*g)), (byte)(255 * v * (1-s+s*b)));
    }
    private static Point At(Point center, double r, double a) => new(center.X + r * Math.Cos(a), center.Y + r * Math.Sin(a));
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var radius = Math.Min(Bounds.Width, Bounds.Height) / 2 - 9;
        if (radius <= 0) return;
        for (var i = 0; i < 180; i++)
        {
            var a = i * Math.PI / 90;
            for (var j = 0; j < 12; j++)
            {
                var r = radius * j / 12;
                var pen = new Pen(new SolidColorBrush(Hue(i * 2, (j + .5) / 12)), Math.Max(2, r * Math.PI / 90 + 1));
                context.DrawLine(pen, At(center, r, a), At(center, radius * (j + 1) / 12, a));
            }
        }
        var mark = At(center, radius * saturation, hue * Math.PI / 180);
        context.DrawEllipse(null, new Pen(Brushes.Black, 4), mark, 6, 6);
        context.DrawEllipse(null, new Pen(Brushes.White, 2), mark, 6, 6);
    }
    private void Pick(Point p)
    {
        var x = p.X - Bounds.Width / 2;
        var y = p.Y - Bounds.Height / 2;
        var r = Math.Min(Bounds.Width, Bounds.Height) / 2 - 9;
        if (r <= 0) return;
        hue = Math.Atan2(y, x) * 180 / Math.PI;
        saturation = Math.Clamp(Math.Sqrt(x*x+y*y) / r, 0, 1);
        Picked?.Invoke(Hue(hue, saturation, value < .10 ? 1 : value));
        InvalidateVisual();
    }
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Pointer.Capture(this); Pick(e.GetPosition(this)); e.Handled = true;
    }
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) Pick(e.GetPosition(this));
    }
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    { base.OnPointerReleased(e); e.Pointer.Capture(null); }
}

internal sealed class TunnelRadar : Control
{
    private readonly VpnStage stage;
    private readonly Color tone;
    private readonly bool motion;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly System.Diagnostics.Stopwatch time = new();
    public TunnelRadar(VpnStage stage, Color accent, Color good, Color warn, Color muted, bool motion)
    {
        this.stage = stage; this.motion = motion;
        tone = stage switch { VpnStage.Connected => good, VpnStage.Error or VpnStage.ServerUnavailable => warn,
            _ => accent };
        IsHitTestVisible = false;
        timer.Tick += (_, _) => { if (IsEffectivelyVisible) InvalidateVisual(); };
        AttachedToVisualTree += (_, _) => { time.Restart(); if (motion && stage is VpnStage.Connecting or VpnStage.Reconnecting or VpnStage.Disconnecting or VpnStage.Connected) timer.Start(); };
        DetachedFromVisualTree += (_, _) => { timer.Stop(); time.Stop(); };
    }
    private static Point At(Point center, double r, double a) => new(center.X + r * Math.Cos(a), center.Y + r * Math.Sin(a));
    private Pen Ink(double alpha, double width = 1) => new(new SolidColorBrush(Color.FromArgb((byte)(255 * alpha), tone.R, tone.G, tone.B)), width);
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var c = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var r = Math.Min(Bounds.Width, Bounds.Height) / 2 - 8;
        if (r <= 0) return;
        var t = motion ? time.Elapsed.TotalSeconds : 0;
        var busy = stage is VpnStage.Connecting or VpnStage.Reconnecting or VpnStage.Disconnecting;
        var live = stage == VpnStage.Connected;
        foreach (var k in new[] { .48, .68, .94 }) context.DrawEllipse(null, Ink(.20), c, r*k, r*k);
        for (var i = 0; i < 60; i++)
        {
            var a = i * Math.PI / 30;
            context.DrawLine(Ink(i % 5 == 0 ? .55 : .22), At(c, r*(i % 5 == 0 ? .98 : 1.02), a), At(c, r*1.07, a));
        }
        var angle = t * (busy ? 3.2 : live ? .32 : 0);
        for (var j = 0; j < 4; j++)
        {
            for (var i = 0; i < 24; i++)
            {
                var a = angle + j * Math.PI / 2 + i * .045;
                context.DrawLine(Ink((busy || live) ? .35 + i / 40.0 : .38, 4), At(c,r*.83,a), At(c,r*.83,a+.046));
            }
        }
        if (live && motion)
        {
            var p = t % 2.4 / 2.4;
            context.DrawEllipse(null, Ink((1-p)*.28), c, r*(.35+.55*p), r*(.35+.55*p));
        }
        var s = r*.22;
        var pen = Ink(.95, 2);
        if (live)
        {
            context.DrawLine(pen, new Point(c.X-s, c.Y), new Point(c.X-s*.25,c.Y+s*.65));
            context.DrawLine(pen, new Point(c.X-s*.25,c.Y+s*.65), new Point(c.X+s,c.Y-s*.7));
        }
        else
        {
            context.DrawEllipse(null, pen, c, s, s);
            context.DrawLine(pen, new Point(c.X,c.Y-s*1.35), new Point(c.X,c.Y));
        }
    }
}

internal sealed class CipherMark : Control
{
    private readonly Color accent, grid;
    public CipherMark(Color accent, Color grid)
    { this.accent = accent; this.grid = grid; IsHitTestVisible = false; }
    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        var scale = Math.Min(Bounds.Width, Bounds.Height) / 180;
        if (scale <= 0) return;
        var center = new Point(Bounds.Width/2, Bounds.Height/2);
        Point At(double x, double y) => new(center.X+x*scale, center.Y+y*scale);
        var faint = new Pen(new SolidColorBrush(grid), 1);
        var ink = new Pen(new SolidColorBrush(accent), 2.5);
        for (int i = -72; i <= 72; i += 12)
        {
            dc.DrawLine(faint, At(i,-72), At(i,72));
            dc.DrawLine(faint, At(-72,i), At(72,i));
        }
        dc.DrawEllipse(null, faint, center, 75*scale,75*scale);
        dc.DrawEllipse(null, faint, center, 57*scale,57*scale);
        // Original angular cipher emblem, not a character or an embedded image.
        dc.DrawLine(ink, At(-24,-42), At(-44,-42));
        dc.DrawLine(ink, At(-44,-42), At(-44,42));
        dc.DrawLine(ink, At(-44,42), At(-24,42));
        dc.DrawLine(ink, At(24,-42), At(44,-42));
        dc.DrawLine(ink, At(44,-42), At(44,42));
        dc.DrawLine(ink, At(44,42), At(24,42));
        dc.DrawLine(ink, At(-16,32), At(16,-32));
        foreach (var x in new[] {-72,72})
        foreach (var y in new[] {-72,72})
            dc.DrawEllipse(new SolidColorBrush(accent), null, At(x,y),2*scale,2*scale);
    }
}
