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

internal sealed class NetworkAtlas : Control
{
    private readonly Palette palette;
    private readonly AtlasCamera camera;
    private readonly AtlasLocation? selected;
    private readonly AtlasLocation[] available;
    private readonly VpnStage stage;
    private readonly bool motion;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(20) };
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    public NetworkAtlas(Palette palette, AtlasCamera camera, VpnNode? target, IReadOnlyList<VpnNode> nodes, VpnStage stage, bool motion)
    {
        this.palette = palette; this.camera = camera; this.stage = stage; this.motion = motion;
        selected = AtlasData.Find(target);
        available = nodes.Where(n=>n.Status=="online").Select(AtlasData.Find).OfType<AtlasLocation>().Distinct().ToArray();
        camera.Set(target?.Id, selected, stage, motion);
        ClipToBounds = true;
        IsHitTestVisible = false;
        timer.Tick += (_,_) => { if (IsEffectivelyVisible && TopLevel.GetTopLevel(this) is Window { IsVisible: true, WindowState: not WindowState.Minimized }) InvalidateVisual(); };
        AttachedToVisualTree += (_,_) => { if (motion) timer.Start(); };
        DetachedFromVisualTree += (_,_) => timer.Stop();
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
        dc.DrawRectangle(new SolidColorBrush(palette.Bg),null,new Rect(0,0,w,h));
        // True world coordinates: a geographic graticule, not imaginary network paths.
        var grid=Line(palette.Muted,.10);
        for(int lon=-180;lon<=180;lon+=15)
            dc.DrawLine(grid,P(lon,-60),P(lon,85));
        for(int lat=-60;lat<=90;lat+=15)
            dc.DrawLine(grid,P(-180,lat),P(180,lat));
        using(dc.PushTransform(new Matrix(s,0,0,s,tx,ty)))
        {
            dc.DrawGeometry(Ink(palette.Accent,.085),Line(palette.Accent,.54,.9/s),AtlasData.Land);
            dc.DrawGeometry(null,Line(palette.Accent,.26,.7/s),AtlasData.Borders);
        }

        // A slow illumination sweep; no simulated packets, progress or fake telemetry.
        if (motion)
        {
            var scan = ((t*.14)%1)*w;
            for(int i=0;i<24;i++)
            {
                var x=scan-i*3;
                dc.DrawLine(Line(palette.Accent,.14*Math.Pow(1-i/24.0,2),3),new Point(x,0),new Point(x,h));
            }
        }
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
            if(labelWidth<w-20)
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

/// <summary>Original faceted, anonymous mask badge. Vector drawing, tinted by the user's theme.</summary>
internal sealed class IdentitySeal : Control
{
    private readonly Color accent, surface;
    private readonly bool motion;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly Geometry Mask = Geometry.Parse("M 40,13 L 58,20 68,40 61,61 40,76 19,61 12,40 22,20 Z");
    private static readonly Geometry Face = Geometry.Parse("M 40,18 L 56,25 60,41 54,59 40,70 26,59 20,41 24,25 Z");
    public IdentitySeal(Color accent, Color surface, bool motion)
    {
        this.accent=accent;this.surface=surface;this.motion=motion;
        IsHitTestVisible=false;
        timer.Tick+=(_,_)=>{if(IsEffectivelyVisible)InvalidateVisual();};
        AttachedToVisualTree+=(_,_)=>{if(motion)timer.Start();};
        DetachedFromVisualTree+=(_,_)=>timer.Stop();
    }
    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        var s=Math.Min(Bounds.Width,Bounds.Height)/80;
        if(s<=0)return;
        var time=motion?Clock.Elapsed.TotalSeconds:0;
        SolidColorBrush B(double a)=>new(Color.FromArgb((byte)(255*Math.Clamp(a,0,1)),accent.R,accent.G,accent.B));
        using var transform=dc.PushTransform(new Matrix(s,0,0,s,(Bounds.Width-80*s)/2,(Bounds.Height-80*s)/2));
        dc.DrawEllipse(B(.055),new Pen(B(.24),.8),new Point(40,40),38,38);
        dc.DrawGeometry(new SolidColorBrush(surface),new Pen(B(.8),1.25),Mask);
        dc.DrawGeometry(B(.10),new Pen(B(.38),.7),Face);
        var pen=new Pen(B(.9),1.45);
        dc.DrawLine(pen,new Point(25,34),new Point(36,37));
        dc.DrawLine(pen,new Point(44,37),new Point(55,34));
        dc.DrawLine(pen,new Point(25,40),new Point(34,40));
        dc.DrawLine(pen,new Point(46,40),new Point(55,40));
        dc.DrawLine(pen,new Point(40,38),new Point(37,48));
        dc.DrawLine(pen,new Point(37,48),new Point(43,48));
        dc.DrawLine(pen,new Point(29,51),new Point(37,55));
        dc.DrawLine(pen,new Point(37,55),new Point(40,52));
        dc.DrawLine(pen,new Point(40,52),new Point(43,55));
        dc.DrawLine(pen,new Point(43,55),new Point(51,51));
        dc.DrawLine(pen,new Point(40,59),new Point(40,65));
        if(motion)
        {
            var y=21+((time*.28)%1)*46;
            dc.DrawLine(new Pen(B(.35),1),new Point(19,y),new Point(61,y));
        }
    }
}
