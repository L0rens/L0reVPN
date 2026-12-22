using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using LoreVpn.Core;

namespace LoreVpn.App;

internal readonly record struct AtlasLocation(string City, string Country, double Longitude, double Latitude);

/// <summary>Local public-domain Natural Earth geography. No location service, network calls or IP lookup.</summary>
internal static class AtlasData
{
    private sealed record Store(StreamGeometry Land, StreamGeometry Borders, Dictionary<string, AtlasLocation> Cities);
    private static readonly Lazy<Store> Data = new(Load);
    private static Store Load()
    {
        using var stream = typeof(AtlasData).Assembly.GetManifestResourceStream("L0reVPN.NetworkAtlas.json")
            ?? throw new InvalidOperationException("Network atlas resource is missing.");
        using var json = JsonDocument.Parse(stream);
        var land = new StreamGeometry();
        using (var ctx = land.Open())
        {
            foreach (var polygon in json.RootElement.GetProperty("land").EnumerateArray())
            {
                bool first = true;
                foreach (var coordinate in polygon.EnumerateArray())
                {
                    var p = new Point(coordinate[0].GetDouble(), -coordinate[1].GetDouble());
                    if (first) { ctx.BeginFigure(p, true); first = false; }
                    else ctx.LineTo(p);
                }
                if (!first) ctx.EndFigure(true);
            }
        }
        var borders = new StreamGeometry();
        using (var ctx = borders.Open())
        {
            foreach (var line in json.RootElement.GetProperty("borders").EnumerateArray())
            {
                bool first = true;
                foreach (var coordinate in line.EnumerateArray())
                {
                    var p = new Point(coordinate[0].GetDouble(), -coordinate[1].GetDouble());
                    if (first) { ctx.BeginFigure(p, false); first = false; }
                    else ctx.LineTo(p);
                }
                if (!first) ctx.EndFigure(false);
            }
        }
        var cities = new Dictionary<string, AtlasLocation>(StringComparer.Ordinal);
        foreach (var city in json.RootElement.GetProperty("cities").EnumerateArray())
        {
            var country = city[0].GetString()!;
            var name = city[1].GetString()!;
            var ascii = city[2].GetString()!;
            var loc = new AtlasLocation(name, country, city[3].GetDouble(), city[4].GetDouble());
            cities.TryAdd(Key(country, name), loc);
            cities.TryAdd(Key(country, ascii), loc);
        }
        return new Store(land, borders, cities);
    }
    private static string Key(string country, string city) => country.ToUpperInvariant() + ":" +
        string.Concat(city.Normalize(NormalizationForm.FormD).Where(c => char.IsLetterOrDigit(c)).Select(char.ToUpperInvariant));
    public static StreamGeometry Land => Data.Value.Land;
    public static StreamGeometry Borders => Data.Value.Borders;
    public static AtlasLocation? Find(VpnNode? node)
    {
        if (node is null || string.IsNullOrWhiteSpace(node.City)) return null;
        return Data.Value.Cities.TryGetValue(Key(Countries.Code(node.Country), node.City), out var loc) ? loc : null;
    }
}

/// <summary>Keep the camera state outside the rebuilt control tree. Repeated pings do not restart the transition.</summary>
internal sealed class AtlasCamera
{
    internal readonly record struct View(double Longitude, double Latitude, double Zoom);
    private View from = new(0, 12, 1), to = new(0, 12, 1);
    private long started = Stopwatch.GetTimestamp();
    private Guid? node;
    private VpnStage stage;
    public void Set(Guid? id, AtlasLocation? loc, VpnStage state, bool motion)
    {
        var zoom = loc is null ? 1 : state switch
        {
            VpnStage.Connected => 3.25,
            VpnStage.Connecting or VpnStage.Reconnecting => 1.85,
            _ => 1
        };
        var target = loc is { } p && zoom > 1 ? new View(p.Longitude, p.Latitude, zoom) : new View(0, 12, 1);
        if (!motion) { from = to = target; node = id; stage = state; return; }
        if (target == to && node == id && stage == state) return;
        from = Current(true); to = target; node = id; stage = state; started = Stopwatch.GetTimestamp();
    }
    public double Age => (Stopwatch.GetTimestamp()-started)/(double)Stopwatch.Frequency;
    public View Current(bool motion)
    {
        if (!motion) return to;
        var t = Math.Clamp(Age/1.05, 0, 1);
        var eased = 1-Math.Pow(1-t,4);
        return new View(from.Longitude+(to.Longitude-from.Longitude)*eased,
            from.Latitude+(to.Latitude-from.Latitude)*eased, from.Zoom+(to.Zoom-from.Zoom)*eased);
    }
}

internal sealed class NetworkAtlas : Grid
{
    private readonly AtlasSurface surface;
    private readonly AtlasOverlay overlay;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private AtlasCamera.View last;
    public NetworkAtlas(Palette palette, AtlasCamera camera, VpnNode? target, IReadOnlyList<VpnNode> nodes, VpnStage stage, bool motion)
    {
        camera.Set(target?.Id, AtlasData.Find(target), stage, motion);
        ClipToBounds = true; IsHitTestVisible = false;
        surface = new AtlasSurface(palette, camera, motion);
        overlay = new AtlasOverlay(palette, camera, target, nodes, stage, motion);
        Children.Add(surface); Children.Add(overlay);
        last = camera.Current(motion);
        timer.Tick += (_,_) =>
        {
            if (!IsEffectivelyVisible || TopLevel.GetTopLevel(this) is not Window { IsVisible:true, WindowState:not WindowState.Minimized }) return;
            var current = camera.Current(motion);
            if (current != last) { last = current; surface.InvalidateVisual(); }
            overlay.InvalidateVisual();
        };
        AttachedToVisualTree += (_,_) => { if (motion) timer.Start(); };
        DetachedFromVisualTree += (_,_) => timer.Stop();
    }
}

internal sealed class AtlasSurface : Control
{
    private readonly Palette palette;
    private readonly AtlasCamera camera;
    private readonly bool motion;
    public AtlasSurface(Palette palette, AtlasCamera camera, bool motion)
    { this.palette=palette;this.camera=camera;this.motion=motion;IsHitTestVisible=false;ClipToBounds=true; }
    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        var w=Bounds.Width;var h=Bounds.Height;
        if(w<30||h<30)return;
        var v=camera.Current(motion);
        var s=Math.Min((w-22)/360,(h-18)/148)*v.Zoom;
        var tx=w/2-v.Longitude*s;var ty=h/2+v.Latitude*s;
        Point P(double x,double y)=>new(x*s+tx,-y*s+ty);
        SolidColorBrush Ink(Color c,double a)=>new(Color.FromArgb((byte)(255*a),c.R,c.G,c.B));
        using var clip=dc.PushClip(new Rect(0,0,w,h));
        dc.DrawRectangle(new SolidColorBrush(palette.Bg),null,new Rect(0,0,w,h));
        var grid=new Pen(Ink(palette.Muted,.10),1);
        for(int lon=-180;lon<=180;lon+=15)dc.DrawLine(grid,P(lon,-60),P(lon,85));
        for(int lat=-60;lat<=90;lat+=15)dc.DrawLine(grid,P(-180,lat),P(180,lat));
        using(dc.PushTransform(new Matrix(s,0,0,s,tx,ty)))
        {
            dc.DrawGeometry(Ink(palette.Accent,.09),new Pen(Ink(palette.Accent,.62),.9/s),AtlasData.Land);
            dc.DrawGeometry(null,new Pen(Ink(palette.Accent,.29),.7/s),AtlasData.Borders);
        }
    }
}

internal sealed class AtlasOverlay : Control
{
    private readonly Palette palette;
    private readonly AtlasCamera camera;
    private readonly AtlasLocation? selected;
    private readonly AtlasLocation[] available;
    private readonly VpnStage stage;
    private readonly bool motion;
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    public AtlasOverlay(Palette palette, AtlasCamera camera, VpnNode? target, IReadOnlyList<VpnNode> nodes, VpnStage stage, bool motion)
    {
        this.palette = palette; this.camera = camera; this.stage = stage; this.motion = motion;
        selected = AtlasData.Find(target);
        available = nodes.Where(n=>n.Status=="online").Select(AtlasData.Find).OfType<AtlasLocation>().Distinct().ToArray();
        ClipToBounds = true;
        IsHitTestVisible = false;
    }
    private static SolidColorBrush Ink(Color c, double alpha) => new(Color.FromArgb((byte)(Math.Clamp(alpha,0,1)*255),c.R,c.G,c.B));
    private static Pen Line(Color c, double alpha, double width = 1) => new(Ink(c,alpha),width);
    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        var w=Bounds.Width; var h=Bounds.Height;
        if(w<30 || h<30) return;
        var t=motion?Clock.Elapsed.TotalSeconds:0;
        var v=camera.Current(motion);
        var s=Math.Min((w-22)/360,(h-18)/148)*v.Zoom;
        var tx=w/2-v.Longitude*s;
        var ty=h/2+v.Latitude*s;
        Point P(double x,double y)=>new(x*s+tx,-y*s+ty);
        using var clip=dc.PushClip(new Rect(0,0,w,h));
        foreach(var loc in available)
        {
            if(selected==loc)continue;
            var p=P(loc.Longitude,loc.Latitude);
            dc.DrawEllipse(Ink(palette.Accent,.45),null,p,2.4,2.4);
        }
        if(selected is { } target)
        {
            var p=P(target.Longitude,target.Latitude);
            var active=stage==VpnStage.Connected;
            var pending=stage is VpnStage.Connecting or VpnStage.Reconnecting or VpnStage.Disconnecting;
            var tone=palette.Accent;
            var fade=motion?Math.Clamp(camera.Age/1.0,0,1):1;
            var axis=Line(tone,active ? .26 : .18);
            dc.DrawLine(axis,new Point(0,p.Y),new Point(w,p.Y));
            dc.DrawLine(axis,new Point(p.X,0),new Point(p.X,h));
            if(motion)
            {
                if (active || pending)
                {
                    var reach=Math.Min(w,h)*.43;
                    var angle=t*(pending?2.8:.95);
                    for(int i=0;i<24;i++)
                    {
                        var a=angle-i*.026;
                        var end=new Point(p.X+Math.Cos(a)*reach,p.Y+Math.Sin(a)*reach);
                        dc.DrawLine(Line(tone,.14*Math.Pow(1-i/24.0,2),2.6),p,end);
                    }
                    dc.DrawLine(Line(tone,.70,1.3),p,new Point(p.X+Math.Cos(angle)*reach,p.Y+Math.Sin(angle)*reach));
                    foreach(var rr in new[]{reach*.4,reach*.72,reach})
                        dc.DrawEllipse(null,Line(tone,.16),p,rr,rr);
                }
                for(int i=0;i<3;i++)
                {
                    var wave=(t/(pending?1.15:2.6)+i/3.0)%1;
                    var radius=9+wave*(active?56:pending?48:30);
                    dc.DrawEllipse(null,Line(tone,(1-wave)*(active ? .65 : .27)),p,radius,radius);
                }
                if(camera.Age<1.6 && active)
                {
                    var flash=Math.Clamp(camera.Age/1.6,0,1);
                    dc.DrawEllipse(null,Line(tone,(1-flash)*.85,2),p,12+flash*92,12+flash*92);
                }
            }
            dc.DrawEllipse(Ink(tone,.12),Line(tone,.6),p,16,16);
            dc.DrawEllipse(null,Line(tone,.90,1.5),p,9,9);
            dc.DrawEllipse(Ink(tone,active ? 1 : .75),null,p,4,4);
            var city = new FormattedText(target.City.ToUpperInvariant() + " / " + target.Country, CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface(new FontFamily("avares://LoreVpn/Fonts#JetBrains Mono")), 11, Ink(palette.Text,1));
            var labelWidth=city.Width+18;
            if(labelWidth<w-20 && h>=40)
            {
                var left=Math.Clamp(p.X+34,8,w-labelWidth-8);
                var top=Math.Clamp(p.Y-34,8,h-31);
                var labelRect=new Rect(left,top,labelWidth,23);
                dc.DrawLine(Line(tone,.5),p,new Point(left,top+11));
                dc.DrawRectangle(new SolidColorBrush(palette.Bg),Line(tone,.65),labelRect);
                dc.DrawText(city,new Point(left+9,top+4));
            }
            var ticks=Line(tone,.65,1.5);
            for(int i=0;i<4;i++)
            {
                double a=i*Math.PI/2;
                Point At(double r)=>new(p.X+Math.Cos(a)*r,p.Y+Math.Sin(a)*r);
                dc.DrawLine(ticks,At(20),At(26+4*fade));
            }
        }
        // Deliberate angular framing gives the map a technical finish without obscuring it.
        var edge=Line(palette.Accent,.60,1.2);
        foreach(var (x,y,dx,dy) in new[]{(5d,5d,1d,1d),(w-5,5d,-1d,1d),(5d,h-5,1d,-1d),(w-5,h-5,-1d,-1d)})
        {
            dc.DrawLine(edge,new Point(x,y),new Point(x+dx*18,y));
            dc.DrawLine(edge,new Point(x,y),new Point(x,y+dy*18));
        }
    }
}

/// <summary>Minimal identity mark shared with the desktop title bar; follows the current accent.</summary>
internal sealed class IdentitySeal : TextBlock
{
    public IdentitySeal(Color accent)
    {
        Text = "[/]";
        FontFamily = new FontFamily("avares://LoreVpn/Fonts#JetBrains Mono");
        FontSize = 36;
        FontWeight = FontWeight.Bold;
        Foreground = new SolidColorBrush(accent);
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        TextAlignment = TextAlignment.Center;
        IsHitTestVisible = false;
    }
}
