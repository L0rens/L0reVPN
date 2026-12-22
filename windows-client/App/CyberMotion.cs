using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace LoreVpn.App;

// All animation is local to the content or indicator. Never transform the
// native window, navigation bar, or the atlas's geographic drawing surface.
internal sealed class PageDeck : Grid
{
    private readonly ContentControl host = new();
    private readonly PageVeil veil;
    public PageDeck(Palette palette)
    {
        ClipToBounds = true;
        veil = new PageVeil(palette);
        Children.Add(host);
        Children.Add(veil);
    }
    public void ShowPage(Control page, bool animate)
    {
        host.Content = page;
        if (animate && HackerAppearance.Motion) veil.Begin();
        else if (!HackerAppearance.Motion) veil.Finish();
    }
}

// One short, restrained dissolve. Only a translucent flat overlay is drawn;
// no page transforms, old page layers, animated clipping or moving hit areas.
internal sealed class PageVeil : Control
{
    private readonly SolidColorBrush shade;
    private readonly Stopwatch clock = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private const double Duration = 230;
    internal bool Running => timer.IsEnabled;
    public PageVeil(Palette palette)
    {
        shade = new SolidColorBrush(palette.Bg);
        IsHitTestVisible = false;
        timer.Tick += (_,_) =>
        {
            if (clock.Elapsed.TotalMilliseconds >= Duration) Finish();
            else InvalidateVisual();
        };
        DetachedFromVisualTree += (_,_) => Finish();
    }
    public void Begin()
    {
        clock.Restart(); timer.Start(); InvalidateVisual();
    }
    public void Finish() { timer.Stop(); clock.Stop(); InvalidateVisual(); }
    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        if (!Running || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var t = Math.Clamp(clock.Elapsed.TotalMilliseconds / Duration, 0, 1);
        using var opacity = dc.PushOpacity(.46 * (1-t) * (1-t));
        dc.DrawRectangle(shade, null, new Rect(Bounds.Size));
    }
}

internal sealed class TabTrack : Control
{
    private readonly Color accent;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly Stopwatch clock = new();
    private double fromX, fromW, toX, toW;
    private bool initialized;
    public TabTrack(Color accent)
    {
        this.accent=accent;
        IsHitTestVisible=false;
        timer.Tick+=(_,_)=>{if(clock.Elapsed.TotalMilliseconds>=240)timer.Stop();InvalidateVisual();};
        DetachedFromVisualTree+=(_,_)=>timer.Stop();
    }
    private (double X,double W) Position()
    {
        var t=timer.IsEnabled?Math.Clamp(clock.Elapsed.TotalMilliseconds/240,0,1):1;
        var u=t*t*(3-2*t);
        return (fromX+(toX-fromX)*u,fromW+(toW-fromW)*u);
    }
    public void Select(double x,double width,bool animate)
    {
        if(initialized&&toX==x&&toW==width) { if (!animate && !HackerAppearance.Motion) { timer.Stop(); InvalidateVisual(); } return; }
        var current=Position();
        fromX=initialized?current.X:x;fromW=initialized?current.W:width;
        toX=x;toW=width;
        if(initialized&&animate){clock.Restart();timer.Start();}else timer.Stop();
        initialized=true;InvalidateVisual();
    }
    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        if(!initialized)return;
        var (x,w)=Position();var y=Bounds.Height-2;
        SolidColorBrush Ink(double a)=>new(Color.FromArgb((byte)(255*a),accent.R,accent.G,accent.B));
        if (w <= 4 || y < 2) return;
        dc.DrawRectangle(Ink(.12),null,new Rect(x+3,y-3,w-6,5));
        dc.DrawRectangle(Ink(.95),null,new Rect(x+3,y,w-6,2));
    }
}

// Decorative visual only; no simulated handshakes or progress percentages.
internal sealed class SignalRail : Control
{
    private readonly Color tone;
    private readonly bool motion, live;
    private readonly DispatcherTimer timer = new() { Interval=TimeSpan.FromMilliseconds(25) };
    private static readonly Stopwatch Clock=Stopwatch.StartNew();
    public SignalRail(Color tone,bool motion,bool live)
    {
        this.tone=tone;this.motion=motion;this.live=live;
        IsHitTestVisible=false;ClipToBounds=true;
        timer.Tick+=(_,_)=>{if(IsEffectivelyVisible && TopLevel.GetTopLevel(this) is Window { IsVisible:true, WindowState:not WindowState.Minimized })InvalidateVisual();};
        AttachedToVisualTree+=(_,_)=>{if(motion&&live)timer.Start();};
        DetachedFromVisualTree+=(_,_)=>timer.Stop();
    }
    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        var w=Bounds.Width;var h=Bounds.Height;
        if(w<10||h<2)return;
        SolidColorBrush Ink(double a)=>new(Color.FromArgb((byte)(255*Math.Clamp(a,0,1)),tone.R,tone.G,tone.B));
        var t=motion?Clock.Elapsed.TotalSeconds:0;
        var count=Math.Max(1,(int)(w/8));
        for(int i=0;i<count;i++)
        {
            var glow=live ? .22+.78*Math.Pow((1+Math.Cos(i*.19-t*4))/2,5):.13;
            dc.DrawRectangle(Ink(glow),null,new Rect(i*8,h/2-1.5,5,3));
        }
    }
}
