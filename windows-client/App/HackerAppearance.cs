using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using System.Runtime.InteropServices;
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
    private static readonly Lazy<WriteableBitmap> WheelImage = new(CreateWheel);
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
        var image = WheelImage.Value;
        context.DrawImage(image, new Rect(image.Size),
            new Rect(center.X-radius,center.Y-radius,radius*2,radius*2));
        var mark = At(center, radius * saturation, hue * Math.PI / 180);
        context.DrawEllipse(null, new Pen(Brushes.Black, 4), mark, 6, 6);
        context.DrawEllipse(null, new Pen(Brushes.White, 2), mark, 6, 6);
    }
    private static WriteableBitmap CreateWheel()
    {
        const int size = 320;
        var image = new WriteableBitmap(new PixelSize(size,size),new Vector(96,96),PixelFormat.Bgra8888,AlphaFormat.Premul);
        using var buffer = image.Lock();
        var row = new byte[size*4];
        var radius = size/2.0;
        for (int y=0;y<size;y++)
        {
            for (int x=0;x<size;x++)
            {
                var dx=x+.5-radius; var dy=y+.5-radius;
                var distance=Math.Sqrt(dx*dx+dy*dy);
                var alpha=Math.Clamp(radius-distance,0,1);
                var color=Hue(Math.Atan2(dy,dx)*180/Math.PI,Math.Clamp(distance/radius,0,1));
                var i=x*4;
                row[i]=(byte)(color.B*alpha);
                row[i+1]=(byte)(color.G*alpha);
                row[i+2]=(byte)(color.R*alpha);
                row[i+3]=(byte)(255*alpha);
            }
            Marshal.Copy(row,0,IntPtr.Add(buffer.Address,y*buffer.RowBytes),row.Length);
        }
        return image;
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

// A geometric tunnel core. Its motion and colours come exclusively from the
// controller's connection state; the orbit is decorative, not a progress value.
internal sealed class TunnelCore : Control
{
    private readonly VpnStage stage;
    private readonly Color tone, muted;
    private readonly bool motion;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private static readonly System.Diagnostics.Stopwatch time = System.Diagnostics.Stopwatch.StartNew();
    public TunnelCore(VpnStage stage, Color accent, Color good, Color warn, Color muted, bool motion)
    {
        this.stage = stage; this.motion = motion; this.muted = muted;
        tone = stage switch { VpnStage.Connected => good, VpnStage.Error or VpnStage.ServerUnavailable => warn, _ => accent };
        IsHitTestVisible = false;
        timer.Tick += (_, _) => { if (IsEffectivelyVisible) InvalidateVisual(); };
        AttachedToVisualTree += (_, _) =>
        {
            if (motion && stage is VpnStage.Connecting or VpnStage.Reconnecting or VpnStage.Disconnecting or VpnStage.Connected)
                timer.Start();
        };
        DetachedFromVisualTree += (_, _) => timer.Stop();
    }
    private static Point At(Point center, double r, double a) => new(center.X + r * Math.Cos(a), center.Y + r * Math.Sin(a));
    private static Pen Ink(Color color, double alpha, double width = 1) =>
        new(new SolidColorBrush(Color.FromArgb((byte)(255*Math.Clamp(alpha,0,1)),color.R,color.G,color.B)),width);
    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        var c = new Point(Bounds.Width/2,Bounds.Height/2);
        var r = Math.Min(Bounds.Width,Bounds.Height)/2-12;
        if (r <= 0) return;
        var live = stage == VpnStage.Connected;
        var busy = stage is VpnStage.Connecting or VpnStage.Reconnecting or VpnStage.Disconnecting;
        var t = motion ? time.Elapsed.TotalSeconds : 0;
        var phase = busy ? t*2.7 : live ? t*.65 : 0;
        var faint = Ink(muted,.18);
        for (int i=0;i<6;i++)
        {
            var a = Math.PI/3*i-Math.PI/2;
            var next = a+Math.PI/3;
            dc.DrawLine(faint,At(c,r,a),At(c,r,next));
            dc.DrawLine(Ink(tone,.24),At(c,r*.8,a),At(c,r*.8,next));
            dc.DrawLine(faint,At(c,r*.83,a),At(c,r,a));
        }
        // Inner and outer segmented orbits, with an eased moving highlight.
        dc.DrawEllipse(null,Ink(muted,.23),c,r*.61,r*.61);
        dc.DrawEllipse(null,Ink(muted,.15),c,r*.47,r*.47);
        for (int i=0;i<72;i++)
        {
            var a=i*Math.PI/36;
            var highlight=(1+Math.Cos(a-phase))/2;
            var alpha = live || busy ? .17+.76*Math.Pow(highlight,4) : i%6==0 ? .55 : .13;
            var start=At(c,r*.91,a);
            dc.DrawLine(Ink(tone,alpha,i%6==0?2:1.2),start,At(c,r*(i%6==0?1.00:.95),a));
        }
        for (int i=0;i<48;i++)
        {
            var a=i*Math.PI/24;
            var alpha=busy ? .12+.78*Math.Pow((1+Math.Cos(a+phase*1.35))/2,3) : live ? .32+.50*Math.Pow((1+Math.Cos(a-phase))/2,4) : .20;
            dc.DrawLine(Ink(tone,alpha,3.8),At(c,r*.70,a),At(c,r*.70,a+.084));
        }
        if (live && motion)
        {
            var pulse=t%2.8/2.8;
            dc.DrawEllipse(null,Ink(tone,(1-pulse)*.25),c,r*(.47+.4*pulse),r*(.47+.4*pulse));
        }
        // Four reticle marks outside the core, each aligned with a cardinal axis.
        for(int i=0;i<4;i++)
        {
            var a=i*Math.PI/2;
            dc.DrawLine(Ink(tone,.68,1.5),At(c,r*.99,a),At(c,r*1.09,a));
        }
        var s=r*.23;
        var pen=Ink(live||busy?tone:muted,.94,2.7);
        if(live)
        {
            dc.DrawLine(pen,new Point(c.X-s,c.Y),new Point(c.X-s*.25,c.Y+s*.55));
            dc.DrawLine(pen,new Point(c.X-s*.25,c.Y+s*.55),new Point(c.X+s,c.Y-s*.7));
        }
        else
        {
            for(int i=0;i<34;i++)
            {
                var a=-Math.PI*.30+i*Math.PI*1.60/34;
                dc.DrawLine(pen,At(c,s,a),At(c,s,a+Math.PI*1.60/34));
            }
            dc.DrawLine(pen,new Point(c.X,c.Y-s*1.2),new Point(c.X,c.Y));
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
