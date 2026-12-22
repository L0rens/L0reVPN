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
    private readonly RevealCurtain curtain;
    public PageDeck(Palette palette)
    {
        ClipToBounds = true;
        curtain = new RevealCurtain(palette);
        Children.Add(host);
        Children.Add(curtain);
    }
    public void ShowPage(Control page, bool animate, bool forward)
    {
        host.Content = page;
        if (animate) curtain.Begin(forward);
        else if (!HackerAppearance.Motion) curtain.Finish();
    }
}

internal sealed class RevealCurtain : Control
{
    private readonly Palette palette;
    private readonly Stopwatch clock = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private bool forward;
    internal bool Running => timer.IsEnabled;
    public RevealCurtain(Palette palette)
    {
        this.palette = palette;
        IsHitTestVisible = false;
        ClipToBounds = true;
        timer.Tick += (_,_) =>
        {
            if (clock.Elapsed.TotalMilliseconds >= 580) Finish();
            else InvalidateVisual();
        };
        DetachedFromVisualTree += (_,_) => Finish();
    }
    public void Begin(bool forward)
    {
        this.forward = forward;
        clock.Restart(); timer.Start(); InvalidateVisual();
    }
    public void Finish() { timer.Stop(); clock.Stop(); InvalidateVisual(); }
    private SolidColorBrush Ink(double alpha) => new(Color.FromArgb((byte)(Math.Clamp(alpha,0,1)*255),palette.Accent.R,palette.Accent.G,palette.Accent.B));
    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        if (!Running || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var w=Bounds.Width; var h=Bounds.Height;
        var t=Math.Clamp(clock.Elapsed.TotalMilliseconds/580,0,1);
        // Three broad lanes are revealed sequentially by a luminous edge.
        // Old content is never reparented and the incoming controls remain usable.
        using var clip=dc.PushClip(new Rect(0,0,w,h));
        for(int lane=0;lane<3;lane++)
        {
            var top=h*lane/3; var bottom=h*(lane+1)/3;
            var p=Math.Clamp((t-lane*.065)/.84,0,1);
            var eased=p*p*(3-2*p);
            var edge=(w+88)*eased-44;
            if (!forward) edge=w-edge;
            var left=forward?Math.Clamp(edge,0,w):0;
            var right=forward?w:Math.Clamp(edge,0,w);
            if(right>left)dc.DrawRectangle(new SolidColorBrush(palette.Bg),null,new Rect(left,top,right-left,bottom-top));
            if(p<=0 || p>=1)continue;
            for(int i=0;i<16;i++)
            {
                var x=edge+(forward?-1:1)*i*3;
                dc.DrawRectangle(Ink(.19*Math.Pow(1-i/16.0,2)),null,new Rect(x,top,3,bottom-top));
            }
            dc.DrawLine(new Pen(Ink(.88),1.5),new Point(edge,top+2),new Point(edge,bottom-2));
            for(int j=0;j<4;j++)
            {
                var y=top+10+j*5;
                dc.DrawLine(new Pen(Ink(.6),1),new Point(edge+(forward?-12:12),y),new Point(edge+(forward?-3:3),y));
            }
        }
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
        timer.Tick+=(_,_)=>{if(clock.Elapsed.TotalMilliseconds>=380)timer.Stop();InvalidateVisual();};
        DetachedFromVisualTree+=(_,_)=>timer.Stop();
    }
    private (double X,double W) Position()
    {
        var t=timer.IsEnabled?Math.Clamp(clock.Elapsed.TotalMilliseconds/380,0,1):1;
        var u=1-Math.Pow(1-t,4);
        return (fromX+(toX-fromX)*u,fromW+(toW-fromW)*u);
    }
    public void Select(double x,double width,bool animate)
    {
        if(initialized&&toX==x&&toW==width)return;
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
        for(int i=5;i>0;i--)
            dc.DrawRectangle(Ink(.025*(6-i)),null,new Rect(x-i,y-i,w+i*2,i+2));
        dc.DrawRectangle(Ink(.95),null,new Rect(x,y,w,2));
        dc.DrawRectangle(Ink(.55),null,new Rect(x,y-4,9,3));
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
