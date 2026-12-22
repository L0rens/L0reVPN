using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using System.Net.NetworkInformation;
using System.Diagnostics;

namespace LoreVpn.App;

internal sealed class SignalTrace : Control
{
    private double[] samples;
    private readonly Color tone, grid;
    public SignalTrace(double[] samples, Color tone, Color grid)
    { this.samples = samples; this.tone = tone; this.grid = grid; IsHitTestVisible = false; }
    public void Set(double[] values) { samples = values; InvalidateVisual(); }
    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        var w = Bounds.Width; var h = Bounds.Height;
        if (w <= 4 || h <= 4) return;
        var gridPen = new Pen(new SolidColorBrush(grid), 1);
        for (int i = 1; i <= 3; i++)
            dc.DrawLine(gridPen, new Point(0,h*i/4), new Point(w,h*i/4));
        if (samples.Length == 0) return;
        var max = Math.Max(1, samples.Max()) * 1.15;
        var pen = new Pen(new SolidColorBrush(tone), 1.6);
        Point At(int i) => new(2 + (w-4)*i/Math.Max(1,samples.Length-1), h-2-(h-4)*samples[i]/max);
        if (samples.Length == 1) dc.DrawEllipse(new SolidColorBrush(tone), null, At(0), 2, 2);
        for (int i = 1; i < samples.Length; i++) dc.DrawLine(pen, At(i-1), At(i));
    }
}

internal sealed class TrafficPanel : Grid
{
    private readonly TextBlock rx, tx;
    private readonly SignalTrace down, up;
    private readonly Queue<double> received = new(), sent = new();
    private string? adapter;
    private long previousRx, previousTx, previousTime;
    public TrafficPanel(Color accent, Color text, Color muted, Color grid)
    {
        ColumnDefinitions = new("*,*"); ColumnSpacing = 16;
        var mono = new FontFamily("avares://LoreVpn/Fonts#JetBrains Mono");
        TextBlock Text(string value, double size, Color color) => new()
        { Text = value, FontSize = size, FontFamily = mono, Foreground = new SolidColorBrush(color) };
        rx = Text("—", 18, text); tx = Text("—", 18, text);
        down = new SignalTrace([], accent, grid) { Height = 30 };
        up = new SignalTrace([], accent, grid) { Height = 30 };
        var first = new StackPanel { Spacing = 4, Children = { Text("RX / TUNNEL",10,muted), rx, down } };
        var second = new StackPanel { Spacing = 4, Children = { Text("TX / TUNNEL",10,muted), tx, up } };
        SetColumn(second,1); Children.Add(first); Children.Add(second);
        ToolTip.SetTip(this,"Счётчики интерфейса l0revpn. Если интерфейс недоступен, скорость не отображается.");
    }
    private void Reset()
    { adapter = null; previousTime = 0; rx.Text = tx.Text = "—"; received.Clear(); sent.Clear(); down.Set([]); up.Set([]); }
    private static string Format(double bytes) => bytes >= 125000 ? $"{bytes*8/1000000:F2} Mb/s" : $"{bytes*8/1000:F1} kb/s";
    public void Sample(bool connected)
    {
        if (!connected) { Reset(); return; }
        try
        {
            var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
                n.OperationalStatus == OperationalStatus.Up && string.Equals(n.Name,"l0revpn",StringComparison.OrdinalIgnoreCase));
            if (nic is null) { Reset(); return; }
            var stats = nic.GetIPStatistics();
            var now = Stopwatch.GetTimestamp();
            if (adapter != nic.Id || previousTime == 0 || stats.BytesReceived < previousRx || stats.BytesSent < previousTx)
                Reset();
            else
            {
                var elapsed = (now-previousTime)/(double)Stopwatch.Frequency;
                if (elapsed > 0 && elapsed < 10)
                {
                    var r = (stats.BytesReceived-previousRx)/elapsed;
                    var s = (stats.BytesSent-previousTx)/elapsed;
                    rx.Text = Format(r); tx.Text = Format(s);
                    received.Enqueue(r); sent.Enqueue(s);
                    while (received.Count > 40) received.Dequeue();
                    while (sent.Count > 40) sent.Dequeue();
                    down.Set(received.ToArray()); up.Set(sent.ToArray());
                }
            }
            adapter = nic.Id; previousRx = stats.BytesReceived; previousTx = stats.BytesSent; previousTime = now;
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or InvalidOperationException) { Reset(); }
    }
}

internal static class PageMotion
{
    public static void Enter(Control control)
    {
        var clock = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        control.Opacity = .35;
        timer.Tick += (_,_) =>
        {
            var progress = Math.Min(1,clock.Elapsed.TotalMilliseconds/180);
            control.Opacity = 1-.65*Math.Pow(1-progress,3);
            if (progress >= 1) timer.Stop();
        };
        control.DetachedFromVisualTree += (_,_) => { timer.Stop(); control.Opacity = 1; };
        timer.Start();
    }
    public static void BindButton(Button button)
    {
        var scale = new ScaleTransform(1,1);
        button.RenderTransform = scale;
        button.RenderTransformOrigin = new RelativePoint(.5,.5,RelativeUnit.Relative);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        double target = 1;
        void Move(double value) { target = value; timer.Start(); }
        timer.Tick += (_,_) =>
        {
            var next = scale.ScaleX+(target-scale.ScaleX)*.28;
            if (Math.Abs(next-target)<.001) { next=target; timer.Stop(); }
            scale.ScaleX = scale.ScaleY = next;
        };
        button.PointerEntered += (_,_) => Move(1.012);
        button.PointerExited += (_,_) => Move(1);
        button.PointerPressed += (_,_) => Move(.975);
        button.PointerReleased += (_,_) => Move(button.IsPointerOver ? 1.012 : 1);
        button.DetachedFromVisualTree += (_,_) => timer.Stop();
    }
}
