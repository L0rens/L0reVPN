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

// The sampler belongs to the window, not the current visual tree. Redrawing a
// server card or opening settings must not erase the tunnel's traffic history.
internal sealed class TrafficHistory
{
    private readonly Queue<double> received = new(), sent = new();
    private string? adapter;
    private long previousRx, previousTx, previousTime;
    public double? Rx { get; private set; }
    public double? Tx { get; private set; }
    public double[] Received => received.ToArray();
    public double[] Sent => sent.ToArray();
    public void Reset()
    { adapter = null; previousTime = 0; Rx = Tx = null; received.Clear(); sent.Clear(); }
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
                    Rx = (stats.BytesReceived-previousRx)/elapsed;
                    Tx = (stats.BytesSent-previousTx)/elapsed;
                    received.Enqueue(Rx.Value); sent.Enqueue(Tx.Value);
                    while (received.Count > 40) received.Dequeue();
                    while (sent.Count > 40) sent.Dequeue();
                }
                else Reset();
            }
            adapter = nic.Id; previousRx = stats.BytesReceived; previousTx = stats.BytesSent; previousTime = now;
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or InvalidOperationException) { Reset(); }
    }
}

internal sealed class TrafficPanel : Grid
{
    private readonly TextBlock rx, tx;
    private readonly SignalTrace down, up;
    public TrafficPanel(Color accent, Color text, Color muted, Color grid)
    {
        ColumnDefinitions = new("*,*"); ColumnSpacing = 18;
        var mono = new FontFamily("avares://LoreVpn/Fonts#JetBrains Mono");
        TextBlock Text(string value, double size, Color color) => new()
        { Text = value, FontSize = size, FontFamily = mono, Foreground = new SolidColorBrush(color) };
        rx = Text("—", 22, text); tx = Text("—", 22, text);
        down = new SignalTrace([], accent, grid) { Height = 32 };
        up = new SignalTrace([], accent, grid) { Height = 32 };
        var first = new StackPanel { Spacing = 6, Children = { Text("03 / RX",11,muted), rx, down } };
        var second = new StackPanel { Spacing = 6, Children = { Text("04 / TX",11,muted), tx, up } };
        SetColumn(second,1); Children.Add(first); Children.Add(second);
        ToolTip.SetTip(this,"Реальная скорость интерфейса l0revpn. Если интерфейс недоступен, данные не отображаются.");
    }
    private static string Format(double bytes) => bytes >= 125000 ? $"{bytes*8/1000000:F2} Mb/s" : $"{bytes*8/1000:F1} kb/s";
    public void Refresh(TrafficHistory history)
    {
        rx.Text = history.Rx is { } r ? Format(r) : "—";
        tx.Text = history.Tx is { } t ? Format(t) : "—";
        down.Set(history.Received); up.Set(history.Sent);
    }
}

internal static class PageMotion
{
    public static void Enter(Control control)
    {
        var clock = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        var offset = new TranslateTransform(0, 18);
        control.RenderTransform = offset;
        control.Opacity = .08;
        timer.Tick += (_,_) =>
        {
            var progress = Math.Min(1,clock.Elapsed.TotalMilliseconds/420);
            var remaining = Math.Pow(1-progress,3);
            control.Opacity = 1-.92*remaining;
            offset.Y = 18*remaining;
            if (progress >= 1) timer.Stop();
        };
        control.DetachedFromVisualTree += (_,_) => { timer.Stop(); control.Opacity = 1; offset.Y = 0; };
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
        button.PointerEntered += (_,_) => Move(1.018);
        button.PointerExited += (_,_) => Move(1);
        button.PointerPressed += (_,_) => Move(.955);
        button.PointerReleased += (_,_) => Move(button.IsPointerOver ? 1.018 : 1);
        button.DetachedFromVisualTree += (_,_) => timer.Stop();
    }
}
