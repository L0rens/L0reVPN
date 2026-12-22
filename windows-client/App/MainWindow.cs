using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Notifications;
using Avalonia.Layout;
using Avalonia.Automation;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using LoreVpn.Core;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;
using Rectangle = Avalonia.Controls.Shapes.Rectangle;

namespace LoreVpn.App;

internal sealed class MainWindow : Window
{
    /// <summary>Palette of the current colour scheme; every view is rebuilt from it on each draw.</summary>
    private static Palette P = Palette.Dark;
    private static readonly Lazy<Bitmap> Tai = new(() =>
    {
        using var stream = typeof(MainWindow).Assembly.GetManifestResourceStream("L0reVPN.Tai.webp")
            ?? throw new InvalidOperationException("Tai artwork is missing.");
        return new Bitmap(stream);
    });
    private static readonly FontFamily Mono = new("avares://LoreVpn/Fonts#JetBrains Mono");
    private static readonly string AppVersion =
        typeof(MainWindow).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "";

    private readonly VpnController controller;
    private readonly WindowNotificationManager notices;
    private VpnStage lastNotice;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(25) };
    private readonly ContentControl body = new() { Margin = new Thickness(12, 10, 12, 12) };
    private readonly DispatcherTimer countdown = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Grid frame = new() { RowDefinitions = new("44,*") };
    private readonly Border shell = new() { BorderThickness = new Thickness(1) };
    private Button settingsButton = new();
    private ScrollViewer? serverScroll;
    private TextBlock? remainingText;
    private TextBlock? expiryText;
    private TextBlock? sessionText;
    private TextBlock? retryText;
    private string splitTab = "apps";
    private string programFilter = "";
    private List<ExcludedProgram>? running;
    private NetworkWatch? network;
    private DateTimeOffset lastTick = DateTimeOffset.UtcNow;
    private Border? subscriptionFill;
    private Grid? subscriptionTrack;
    private readonly CancellationTokenSource lifetime = new();
    private ClientView view = new();
    private Guid? selected;
    private string screen = "home";
    private string theme = ThemeChoice.DarkMode;
    private string address;
    private string login = "";
    private bool busy;
    private bool allowClose;
    private bool tickRunning;
    private bool resume;
    private readonly Dictionary<Guid, Queue<double>> latencyHistory = new();
    private string? lastPage;
    private TrafficPanel? trafficPanel;

    public MainWindow(VpnController controller)
    {
        this.controller = controller;
        controller.AutoReconnect = AutoReconnectSetting.Enabled;
        controller.Exclusions = SplitTunnelList.ResolveAsync;
        controller.ExcludedApps = SplitAppsList.Paths;
        controller.LiveExclusions = OperatingSystem.IsWindows();
        address = Settings.Origin;
        Title = "L0reVPN";
        Width = MinWidth = MaxWidth = 1080;
        Height = MinHeight = MaxHeight = 680;
        CanResize = false;
        SystemDecorations = SystemDecorations.None;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Grid.SetRow(body, 1);
        frame.Children.Add(new Border());
        frame.Children.Add(body);
        shell.Child = frame;
        Content = shell;
        notices = new WindowNotificationManager(this) { MaxItems = 2 };
        Closing += async (_, args) =>
        {
            if (allowClose) return;
            args.Cancel = true;
            await HideToTrayAsync();
        };
        countdown.Tick += (_, _) => UpdateSubscription();
        clock.Tick += (_, _) =>
        {
            if (IsVisible && WindowState != WindowState.Minimized) trafficPanel?.Sample(Connected);
            UpdateSession();
            UpdateRetry();
        };
        controller.Changed += update => Dispatcher.UIThread.Post(() =>
        {
            view = update;
            foreach (var node in update.Nodes ?? [])
            {
                if (node.PingMs is not { } ms || node.Status != "online") continue;
                if (!latencyHistory.TryGetValue(node.Id, out var history))
                    latencyHistory[node.Id] = history = new Queue<double>();
                history.Enqueue(ms);
                while (history.Count > 40) history.Dequeue();
            }
            if (update.Account is null) screen = "home";
            if (update.ConnectedServer.HasValue) selected = update.ConnectedServer;
            if (!busy && update.Account is null && update.Message is null) return;
            Draw();
        });
        timer.Tick += async (_, _) =>
        {
            // A long gap between ticks means the computer slept: check the tunnel right away.
            var now = DateTimeOffset.UtcNow;
            var resumed = now - lastTick > TimeSpan.FromSeconds(90);
            lastTick = now;
            if (busy || tickRunning || view.Account is null) return;
            tickRunning = true;
            try { await (resumed ? controller.WakeAsync(lifetime.Token) : controller.TickAsync(lifetime.Token)); }
            finally { tickRunning = false; }
        };
        Opened += async (_, _) =>
        {
            if (timer.IsEnabled) return;
            timer.Start();
            countdown.Start();
            clock.Start();
            network = new NetworkWatch();
            network.Changed += () => Dispatcher.UIThread.Post(async () =>
            {
                if (view.Account is null || lifetime.IsCancellationRequested) return;
                // Windows pins the server route to the old gateway, so rebuild the tunnel there;
                // on Linux wg-quick follows the new route by itself and the retry logic is enough.
                await controller.NetworkChangedAsync(OperatingSystem.IsWindows(), lifetime.Token);
            });
            if (Application.Current?.PlatformSettings is { } platform)
                platform.ColorValuesChanged += (_, _) => Dispatcher.UIThread.Post(() =>
                {
                    if (theme == ThemeChoice.SystemMode) ApplyTheme(theme);
                });
            await DoAsync(async () =>
            {
                await controller.RestoreAsync(address, lifetime.Token);
                view = controller.Current;
                if (view.Account is not null && LoadPreferred() is { } node &&
                    view.Nodes?.Any(candidate => candidate.Id == node && candidate.Status == "online") == true)
                    await controller.ConnectAsync(node, lifetime.Token);
            });
        };
        ApplyTheme(ThemeChoice.Load());
    }

    public event Action? TrayMenuChanged;

    public bool CanToggle => !busy && !IsConnecting &&
        (view.Stage == VpnStage.Connected || CanConnect);
    private bool RetryPending => view.RetryAt is not null && view.Stage is not VpnStage.Connected and not VpnStage.Connecting
        and not VpnStage.Reconnecting and not VpnStage.Disconnecting;
    public bool Connected => view.Stage == VpnStage.Connected;
    private bool IsConnecting => view.Stage is VpnStage.Connecting or VpnStage.Disconnecting or VpnStage.Reconnecting;
    private bool CanConnect => view.Subscription?.Active == true &&
        view.Nodes?.Any(node => node.Id == selected && node.Status == "online") == true;

    /// <summary>Switches the colour scheme without saving it ("dark", "light" or "system").</summary>
    private void ApplyTheme(string choice)
    {
        theme = choice;
        var light = choice == ThemeChoice.LightMode || choice == ThemeChoice.SystemMode &&
            Application.Current?.PlatformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Light;
        P = light ? Palette.Day : Palette.Dark;
        if (HackerAppearance.LoadAccent() is { } accent) P = P.WithAccent(accent);
        RequestedThemeVariant = P.Variant;
        Draw();
    }

    private void ChangeTheme(string choice)
    {
        ThemeChoice.Save(choice);
        ApplyTheme(choice);
    }

    public async Task HideToTrayAsync()
    {
        if (OperatingSystem.IsWindows() || await LinuxTray.IsAvailableAsync()) Hide();
        else WindowState = WindowState.Minimized;
    }

    public void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    public Task ToggleConnectionAsync()
    {
        if (!CanToggle) return Task.CompletedTask;
        return DoAsync(async () =>
        {
            if (controller.Current.Stage == VpnStage.Connected)
            {
                SavePreferred(null);
                await controller.DisconnectAsync(lifetime.Token);
            }
            else if (selected is { } node)
            {
                await controller.ConnectAsync(node, lifetime.Token);
                if (controller.Current.Stage == VpnStage.Connected) SavePreferred(node);
            }
        });
    }

    public async Task ShutdownAsync()
    {
        timer.Stop();
        countdown.Stop();
        clock.Stop();
        network?.Dispose();
        try { await controller.DisconnectAsync(lifetime.Token); }
        finally
        {
            lifetime.Cancel();
            allowClose = true;
        }
    }

    public void ShowStatusNotice(VpnStage stage)
    {
        if (stage == lastNotice || !IsVisible) return;
        lastNotice = stage;
        if (stage == VpnStage.Connected)
            notices.Show(new Notification("L0reVPN", "VPN подключён", NotificationType.Success));
        else if (stage == VpnStage.SubscriptionExpired)
            notices.Show(new Notification("L0reVPN", "VPN отключён. VIP недоступен.", NotificationType.Warning));
    }

    private void Draw()
    {
        var offset = serverScroll?.Offset.Y ?? 0;
        serverScroll = null;
        trafficPanel = null;
        subscriptionTrack = null;
        sessionText = null;
        retryText = null;
        Background = B(P.Bg);
        shell.Background = B(P.Bg);
        shell.BorderBrush = B(P.Stroke);
        frame.Children[0] = TopBar();
        var page = view.Account is null ? "auth" : screen;
        body.Content = view.Account is null ? DrawAuth() : screen switch
        {
            "settings" => DrawSettings(),
            "author" => DrawAuthor(),
            "split" => DrawSplit(),
            _ => DrawHome(offset),
        };
        if (page != lastPage && HackerAppearance.Motion && body.Content is Control next)
            PageMotion.Enter(next);
        lastPage = page;
        TrayMenuChanged?.Invoke();
    }

    private Control TopBar()
    {
        var bar = new Grid { ColumnDefinitions = new("*,Auto"), Background = B(P.Bar) };
        var drag = new Border { Name = "WindowDragRegion", Background = Brushes.Transparent, Padding = new Thickness(12, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
        var mark = new Border
        {
            Width = 26, Height = 26, CornerRadius = new CornerRadius(4),
            Background = B(P.AccentSoft),
            BorderBrush = B(P.AccentStroke), BorderThickness = new Thickness(1),
            Child = Glyph(ShieldPath, B(P.Accent), 15),
        };
        var brand = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 9, VerticalAlignment = VerticalAlignment.Center,
            Children = { mark, Tech("L0reVPN", 15, B(P.Text), true) },
        };
        if (view.Account is not null) brand.Children.Add(StatusPill());
        drag.Child = brand;
        drag.PointerPressed += (_, args) =>
        {
            if (args.GetCurrentPoint(drag).Properties.IsLeftButtonPressed) BeginMoveDrag(args);
        };
        bar.Children.Add(drag);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        var themeName = P.Light ? "Тёмная тема" : "Светлая тема";
        actions.Children.Add(HeaderButton(P.Light ? MoonPath : SunPath, themeName, () =>
        {
            ChangeTheme(P.Light ? ThemeChoice.DarkMode : ThemeChoice.LightMode);
            return Task.CompletedTask;
        }));
        var inSettings = screen is "settings" or "author" or "split";
        var settingsLabel = inSettings ? "К подключению" : "Настройки";
        settingsButton = HeaderButton(inSettings ? HomePath : GearPath, settingsLabel, () =>
        {
            screen = inSettings ? "home" : "settings";
            Draw();
            return Task.CompletedTask;
        });
        settingsButton.IsEnabled = view.Account is not null;
        if (inSettings) settingsButton.Background = B(P.AccentSoft);
        actions.Children.Add(settingsButton);
        actions.Children.Add(new Border { Width = 1, Height = 18, Background = B(P.Stroke), Margin = new Thickness(3, 0) });
        actions.Children.Add(HeaderButton(MinimizePath, "Свернуть", () =>
        {
            WindowState = WindowState.Minimized;
            return Task.CompletedTask;
        }));
        actions.Children.Add(HeaderButton(ClosePath, "Скрыть в трей", HideToTrayAsync));
        Grid.SetColumn(actions, 1);
        bar.Children.Add(actions);
        return new Border { BorderBrush = B(P.Stroke), BorderThickness = new Thickness(0, 0, 0, 1), Child = bar };
    }

    private (string Text, Color Color) StageLook() => view.Stage switch
    {
        VpnStage.Connected => ("Защищено", P.Good),
        VpnStage.Connecting or VpnStage.Reconnecting => ("Подключение…", P.Accent),
        VpnStage.Disconnecting => ("Отключение…", P.Accent),
        VpnStage.Error or VpnStage.ServerUnavailable => ("Нет связи", P.Warn),
        _ => ("Не защищено", P.Muted),
    };

    private Control StatusPill()
    {
        var (text, color) = StageLook();
        return new Border
        {
            Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(8, 3), CornerRadius = new CornerRadius(4),
            Background = B(view.Stage == VpnStage.Connected ? P.GoodSoft : P.AccentSoft), VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                Children =
                {
                    new Ellipse { Width = 7, Height = 7, Fill = B(color), VerticalAlignment = VerticalAlignment.Center },
                    Label(text, 11, B(color), true),
                },
            },
        };
    }

    private Control DrawAuth()
    {
        var askOrigin = string.IsNullOrWhiteSpace(Settings.ConfiguredOrigin);
        var fields = new StackPanel { Spacing = askOrigin ? 7 : 9, VerticalAlignment = VerticalAlignment.Center };
        var heading = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 3) };
        heading.Children.Add(Label("Вход в L0reVPN", 20, B(P.Text), true));
        if (!askOrigin || view.Message is null)
            heading.Children.Add(Label("Логин и пароль выдаёт Telegram-бот.", 12, B(P.Muted)));
        fields.Children.Add(heading);
        if (view.Message is { } message) fields.Children.Add(Feedback(message));
        if (askOrigin)
        {
            var origin = new TextBox { Text = address, Watermark = "https://…/api" };
            origin.TextChanged += (_, _) => address = origin.Text?.Trim() ?? "";
            fields.Children.Add(Field("Адрес API", origin));
        }
        var identifier = new TextBox { Text = login, Watermark = "Логин" };
        identifier.TextChanged += (_, _) => login = identifier.Text?.Trim() ?? "";
        fields.Children.Add(Field("Логин", identifier));
        var password = new TextBox { PasswordChar = '●', Watermark = "Пароль" };
        fields.Children.Add(Field("Пароль", password));
        var submit = Button("Войти", () => DoAsync(async () =>
        {
            var entered = password.Text ?? "";
            password.Clear();
            await controller.LoginAsync(address, login, entered, lifetime.Token);
            if (controller.Current.Account is not null && string.IsNullOrWhiteSpace(Settings.ConfiguredOrigin) &&
                VpnApi.ParseOrigin(address) is { } originUrl)
                Settings.SaveOrigin(originUrl.ToString());
        }), true);
        submit.IsDefault = true;
        submit.Margin = new Thickness(0, 4, 0, 0);
        fields.Children.Add(submit);

        var welcome = new Grid { RowDefinitions = new("*,Auto"), RowSpacing = 8 };
        var spot = Portrait(206, 226, P.HaloIdle);
        spot.HorizontalAlignment = HorizontalAlignment.Center;
        spot.VerticalAlignment = VerticalAlignment.Center;
        welcome.Children.Add(spot);
        var caption = Label("Свободный интернет для своих.", 12.5, B(P.Muted));
        caption.HorizontalAlignment = HorizontalAlignment.Center;
        caption.TextAlignment = TextAlignment.Center;
        Grid.SetRow(caption, 1);
        welcome.Children.Add(caption);
        var art = Hero(welcome, 16);
        return Pair(art, Card(fields, askOrigin ? 16 : 20));
    }

    private Control DrawHome(double oldOffset)
    {
        var nodes = view.Nodes ?? [];
        if (selected is null || !nodes.Any(node => node.Id == selected))
            selected = nodes.FirstOrDefault(node => node.Status == "online")?.Id;
        var choice = nodes.FirstOrDefault(node => node.Id == selected);
        var dashboard = new Grid { ColumnDefinitions = new("150,*,280"), ColumnSpacing = 12 };
        var nav = new StackPanel { Spacing = 10 };
        nav.Children.Add(Tech("WORKSPACE / 01", 11, B(P.Muted)));
        nav.Children.Add(MenuItem(HomePath, "Главная", () => Task.CompletedTask));
        nav.Children.Add(MenuItem(GearPath, "Настройки", () => { screen = "settings"; Draw(); return Task.CompletedTask; }));
        nav.Children.Add(MenuItem(SplitPath, "Раздельный туннель", () => { screen = "split"; Draw(); return LoadRunningAsync(); }));
        nav.Children.Add(new Border { Height = 1, Background = B(P.Stroke), Margin = new Thickness(0, 10) });
        nav.Children.Add(Tech("CORE / SESSION", 10, B(P.Muted)));
        nav.Children.Add(Tech(view.Stage.ToString().ToUpperInvariant(), 12, B(P.Accent), true));
        nav.Children.Add(Tech(choice?.Protocol == "amneziawg" ? "AMNEZIAWG" : choice?.Protocol == "wireguard" ? "WIREGUARD" : "—", 11, B(P.Muted)));
        nav.Children.Add(Tech($"CLIENT {AppVersion}", 10, B(P.Muted)));
        dashboard.Children.Add(Card(nav, 14));
        var main = new Grid { RowDefinitions = new("*,Auto,Auto"), RowSpacing = 10 };
        main.Children.Add(ConnectionCard(choice));
        var details = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 10 };
        var ping = new StackPanel { Spacing = 6, Children = {
            Tech("LATENCY / MS", 10, B(P.Muted)),
            Tech(choice?.PingMs is { } ms ? ms.ToString() : "—", 24, B(P.Accent), true) } };
        if (choice is not null && latencyHistory.TryGetValue(choice.Id, out var history))
            ping.Children.Add(new SignalTrace(history.ToArray(), P.Accent, P.Stroke) { Height = 32 });
        var availability = new StackPanel { Spacing = 6, Children = {
            Tech("NODES / ONLINE", 10, B(P.Muted)),
            Tech($"{nodes.Count(n => n.Status == "online")}/{nodes.Count}", 26, B(P.Text), true) } };
        details.Children.Add(Card(ping, 14));
        var onlineCard = Card(availability, 14);
        Grid.SetColumn(onlineCard, 1); details.Children.Add(onlineCard);
        Grid.SetRow(details, 1); main.Children.Add(details);
        trafficPanel = new TrafficPanel(P.Accent, P.Text, P.Muted, P.Stroke);
        trafficPanel.Sample(Connected);
        var trafficCard = Card(trafficPanel, 12);
        Grid.SetRow(trafficCard, 2); main.Children.Add(trafficCard);
        Grid.SetColumn(main, 1); dashboard.Children.Add(main);
        var catalog = ServerCatalog(nodes, oldOffset);
        Grid.SetColumn(catalog, 2); dashboard.Children.Add(catalog);
        return dashboard;
    }

    private Control ConnectionCard(VpnNode? choice)
    {
        var subscription = view.Subscription;
        var active = subscription?.Active == true;
        var heading = view.Stage switch
        {
            VpnStage.Connected => "VPN подключён",
            VpnStage.Connecting => "Подключаемся…",
            VpnStage.Disconnecting => "Отключаемся…",
            VpnStage.Reconnecting => "Повтор связи…",
            VpnStage.ServerUnavailable => "Узел недоступен",
            VpnStage.Error => "Ошибка VPN",
            _ => active ? "VPN отключён" : "VPN недоступен",
        };
        if (RetryPending) heading = "Нет связи";
        var statusColor = view.Stage == VpnStage.Connected ? P.Good :
            view.Stage is VpnStage.Error or VpnStage.ServerUnavailable ? P.Warn : P.Text;
        var halo = view.Stage switch
        {
            VpnStage.Connected => P.HaloGood,
            VpnStage.Connecting or VpnStage.Reconnecting or VpnStage.Disconnecting => P.HaloBusy,
            VpnStage.Error or VpnStage.ServerUnavailable => P.HaloWarn,
            _ => P.HaloIdle,
        };
        var content = new Grid { RowDefinitions = new("*,Auto,Auto"), RowSpacing = 9 };
        var connection = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 4 };
        var portrait = new TunnelRadar(view.Stage, P.Accent, P.Good, P.Warn, P.Muted, HackerAppearance.Motion) { Width = 126, Height = 126 };
        portrait.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(portrait, 1);
        connection.Children.Add(portrait);
        var summary = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var chips = new WrapPanel { Orientation = Orientation.Horizontal };
        var vipChip = StateChip(active ? "VIP активен" : "Нет VIP", active ? P.Good : P.Warn, active ? P.GoodSoft : P.WarnSoft);
        vipChip.Margin = new Thickness(0, 0, 5, 4);
        chips.Children.Add(vipChip);
        var bypassing = SplitAppsList.Load().Count + SplitTunnelList.Load().Count;
        if (active && bypassing > 0)
        {
            var splitChip = new Border
            {
                Background = B(P.AccentSoft), Padding = new Thickness(7, 3), CornerRadius = new CornerRadius(4),
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 4,
                    Children = { Glyph(SplitPath, B(P.Accent), 11), Label(bypassing.ToString(), 11, B(P.Accent), true) },
                },
            };
            AutomationProperties.SetName(splitChip, $"Мимо VPN: {bypassing}");
            splitChip.Margin = new Thickness(0, 0, 0, 4);
            ToolTip.SetTip(splitChip, "Раздельный туннель включён: часть программ и сайтов идёт мимо VPN, kill-switch выключен.");
            chips.Children.Add(splitChip);
        }
        summary.Children.Add(chips);
        summary.Children.Add(Tech("// TUNNEL STATUS", 11, B(P.Muted)));
        var title = Tech(heading, 24, B(statusColor), true);
        title.LineHeight = 24;
        title.Margin = new Thickness(0, 4, 0, 0);
        summary.Children.Add(title);
        if (choice is not null)
        {
            var place = string.IsNullOrWhiteSpace(choice.City) ? Countries.Name(choice.Country)
                : $"{choice.City}, {Countries.Name(choice.Country)}";
            var where = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 7,
                Children = { CountryBadge(choice.Country, 22), Label(choice.Name, 12.5, B(P.Text), true) },
            };
            ((TextBlock)where.Children[1]).VerticalAlignment = VerticalAlignment.Center;
            summary.Children.Add(where);
            var placeText = Label(place, 11.5, B(P.Muted));
            placeText.TextTrimming = TextTrimming.CharacterEllipsis;
            placeText.TextWrapping = TextWrapping.NoWrap;
            summary.Children.Add(placeText);
        }
        else if (subscription is { Active: false })
            summary.Children.Add(Label("VIP выдаёт администратор сервиса. Напиши ему в Telegram.", 12, B(P.Muted)));
        if (view.Stage == VpnStage.Connected && view.ConnectedAt is not null)
        {
            sessionText = Tech("", 11.5, B(P.Good), true);
            UpdateSession();
            summary.Children.Add(sessionText);
        }
        if (RetryPending)
        {
            retryText = Tech("", 11, B(P.Accent), true);
            UpdateRetry();
            summary.Children.Add(retryText);
        }
        connection.Children.Add(summary);
        content.Children.Add(connection);
        if (active && subscription?.ExpiresAt is not null)
        {
            var widget = SubscriptionWidget();
            Grid.SetRow(widget, 1);
            content.Children.Add(widget);
        }

        var footer = new StackPanel { Spacing = 7 };
        if (view.Message is { } message) footer.Children.Add(Feedback(message));
        if (active || Connected)
        {
            var action = view.Stage switch
            {
                VpnStage.Connected => "Отключиться",
                VpnStage.Disconnecting => "Отключение…",
                VpnStage.Connecting or VpnStage.Reconnecting => "Подключение…",
                _ => "Подключиться",
            };
            var primary = view.Stage != VpnStage.Connected;
            var ink = !CanToggle ? B(P.Light && primary ? P.Good : P.Muted) : primary ? B(P.PrimaryInk) : B(P.Text);
            var powerLabel = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { Glyph(PowerPath, primary ? ink : B(P.Warn), 15), Label(action, 13.5, ink, true) },
            };
            if (RetryPending) ((TextBlock)powerLabel.Children[1]).Text = action = "Повторить сейчас";
            var power = Button(powerLabel, ToggleConnectionAsync, primary);
            power.MinHeight = 42;
            AutomationProperties.SetName(power, action);
            power.IsEnabled = CanToggle;
            if (RetryPending)
            {
                var stop = Button(Glyph(ClosePath, B(P.Muted), 13), () => DoAsync(() => controller.DisconnectAsync(lifetime.Token)));
                stop.Width = 42;
                stop.MinHeight = 42;
                stop.Padding = new Thickness(0);
                AutomationProperties.SetName(stop, "Остановить автоповтор");
                ToolTip.SetTip(stop, "Остановить автоповтор");
                var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 7 };
                row.Children.Add(power);
                Grid.SetColumn(stop, 1);
                row.Children.Add(stop);
                footer.Children.Add(row);
            }
            else footer.Children.Add(power);
        }
        else if (view.Account is { } account)
        {
            footer.Children.Add(Button("Скопировать логин", async () =>
            {
                if (Clipboard is not { } clipboard) return;
                try
                {
                    await clipboard.SetTextAsync(account.Login);
                    notices.Show(new Notification("Логин скопирован", account.Login, NotificationType.Success));
                }
                catch (Exception problem) when (problem is IOException or InvalidOperationException)
                {
                    notices.Show(new Notification("Не удалось скопировать логин", account.Login, NotificationType.Warning));
                }
            }));
        }
        Grid.SetRow(footer, 2);
        content.Children.Add(footer);
        return Hero(content, 15);
    }

    private void UpdateRetry()
    {
        if (retryText is null || view.RetryAt is not { } at) return;
        var left = (int)Math.Ceiling((at - DateTimeOffset.UtcNow).TotalSeconds);
        retryText.Text = left > 0 ? $"Автоповтор через {left} с" : "Автоповтор…";
    }

    private void UpdateSession()
    {
        if (sessionText is null || view.ConnectedAt is not { } since) return;
        var elapsed = DateTimeOffset.Now - since;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        sessionText.Text = $"В сети {(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }

    private Control SubscriptionWidget()
    {
        remainingText = Tech("", 11.5, B(P.Accent), true);
        expiryText = Tech("", 9.5, B(P.Muted));
        expiryText.VerticalAlignment = VerticalAlignment.Center;
        subscriptionTrack = new Grid { ClipToBounds = true };
        subscriptionFill = new Border { CornerRadius = new CornerRadius(3) };
        subscriptionTrack.Children.Add(subscriptionFill);
        var bar = new Border
        {
            Height = 5, CornerRadius = new CornerRadius(3), Background = B(P.Track),
            Child = subscriptionTrack, ClipToBounds = true,
        };
        UpdateSubscription();
        var figures = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 5 };
        figures.Children.Add(remainingText);
        Grid.SetColumn(expiryText, 1);
        figures.Children.Add(expiryText);
        return new Border
        {
            Padding = new Thickness(10, 7), CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1), BorderBrush = B(P.Stroke), Background = B(P.Light ? P.PanelAlt : P.Bg),
            Child = new StackPanel { Spacing = 6, Children = { figures, bar } },
        };
    }

    private void UpdateSubscription()
    {
        if (subscriptionTrack is null || remainingText is null || expiryText is null || subscriptionFill is null ||
            view.Subscription?.ExpiresAt is not { } expiry) return;
        var data = SubscriptionCountdown.Calculate(DateTimeOffset.Now, view.Subscription.StartsAt, expiry);
        var color = B(data.Warning ? P.Warn : P.Accent);
        remainingText.Text = data.Remaining;
        remainingText.Foreground = color;
        expiryText.Text = $"до {expiry.ToLocalTime():dd.MM.yyyy · HH:mm}";
        subscriptionTrack.ColumnDefinitions = new ColumnDefinitions
        {
            new(new GridLength(data.Fraction, GridUnitType.Star)),
            new(new GridLength(1 - data.Fraction, GridUnitType.Star)),
        };
        subscriptionFill.IsVisible = data.Fraction > 0;
        subscriptionFill.Background = color;
    }

    private Control ServerCatalog(IReadOnlyList<VpnNode> nodes, double oldOffset)
    {
        var panel = new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 9 };
        var header = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 8 };
        var title = Label("Серверы", 16, B(P.Text), true);
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);
        if (nodes.Count > 0)
        {
            var online = nodes.Count(node => node.Status == "online");
            var count = new Border
            {
                Padding = new Thickness(7, 2), CornerRadius = new CornerRadius(4), Background = B(P.AccentSoft),
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left,
                Child = Tech($"{online}/{nodes.Count} онлайн", 10, B(P.Accent), true),
            };
            Grid.SetColumn(count, 1);
            header.Children.Add(count);
        }
        var refresh = HeaderButton(RefreshPath, "Обновить серверы", () => DoAsync(() => controller.RefreshAsync(lifetime.Token)));
        refresh.IsEnabled = !busy;
        Grid.SetColumn(refresh, 2);
        header.Children.Add(refresh);
        panel.Children.Add(header);
        if (nodes.Count == 0)
        {
            var empty = new StackPanel
            {
                Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Border
                    {
                        Width = 44, Height = 44, CornerRadius = new CornerRadius(22), Background = B(P.AccentSoft),
                        HorizontalAlignment = HorizontalAlignment.Center, Child = Glyph(GlobePath, B(P.Accent), 22),
                    },
                    Label(view.Subscription?.Active == true ? "Нет доступных серверов" : "Серверы доступны с VIP", 13, B(P.Muted)),
                },
            };
            Grid.SetRow(empty, 1);
            panel.Children.Add(empty);
        }
        else
        {
            var list = new StackPanel { Spacing = 6, Margin = new Thickness(0, 0, nodes.Count > 5 ? 10 : 0, 0) };
            foreach (var node in nodes) list.Children.Add(ServerRow(node));
            var scroll = new ScrollViewer
            {
                Name = "ServerScroll", Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };
            serverScroll = scroll;
            if (oldOffset > 0) scroll.Loaded += (_, _) => scroll.Offset = new Vector(0, oldOffset);
            Grid.SetRow(scroll, 1);
            panel.Children.Add(scroll);
        }
        return Card(panel, 12);
    }

    private Control ServerRow(VpnNode node)
    {
        var isSelected = selected == node.Id;
        var online = node.Status == "online";
        var live = view.Stage == VpnStage.Connected && view.ConnectedServer == node.Id;
        var row = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 9 };
        var badge = CountryBadge(node.Country, 30);
        if (!online) badge.Opacity = 0.5;
        row.Children.Add(badge);
        var name = Label(node.Name, 13, B(online ? P.Text : P.Muted), true);
        name.TextWrapping = TextWrapping.NoWrap;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var place = string.IsNullOrWhiteSpace(node.City) ? Countries.Name(node.Country)
            : $"{node.City} · {Countries.Name(node.Country)}";
        var caption = Label(place, 11, B(P.Muted));
        caption.TextWrapping = TextWrapping.NoWrap;
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        var details = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Children = { name, caption } };
        Grid.SetColumn(details, 1);
        row.Children.Add(details);

        var stats = new StackPanel
        {
            Spacing = 3, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
        };
        if (online)
        {
            var ms = node.PingMs;
            var quality = ms is null ? 0 : ms <= 80 ? 3 : ms <= 160 ? 2 : 1;
            var tone = quality switch { 3 => P.Good, 2 => P.Accent, 1 => P.Warn, _ => P.Muted };
            var latency = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 5, HorizontalAlignment = HorizontalAlignment.Right,
                Children = { SignalBars(quality, tone), Tech(ms is { } value ? $"{value} мс" : "— мс", 10.5, B(tone), true) },
            };
            stats.Children.Add(latency);
            var users = Tech(live ? "вы здесь" : node.IsFull ? "заполнен" : node.ConnectedUsers is { } count ? $"{count} онлайн" : "— онлайн",
                9.5, B(live ? P.Good : node.IsFull ? P.Warn : P.Muted));
            users.HorizontalAlignment = HorizontalAlignment.Right;
            stats.Children.Add(users);
        }
        else stats.Children.Add(Tech("недоступен", 10, B(P.Warn)));
        Grid.SetColumn(stats, 2);
        row.Children.Add(stats);
        ToolTip.SetTip(row, node.Protocol == "amneziawg" ? "AmneziaWG" : "WireGuard");

        if (!online)
            return new Border
            {
                Padding = new Thickness(8, 6), CornerRadius = new CornerRadius(4), Background = B(P.Panel),
                BorderThickness = new Thickness(1), BorderBrush = B(P.Stroke), Child = row, MinHeight = 46,
            };
        var item = Button(row, async () =>
        {
            if (selected == node.Id) return;
            selected = node.Id;
            if (!Connected) Draw();
            else await DoAsync(async () =>
            {
                await controller.ConnectAsync(node.Id, lifetime.Token);
                if (controller.Current.Stage == VpnStage.Connected) SavePreferred(controller.Current.ConnectedServer);
            });
        });
        item.IsEnabled = !busy && !IsConnecting;
        item.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        item.MinHeight = 46;
        item.Padding = new Thickness(8, 6);
        item.CornerRadius = new CornerRadius(4);
        item.Background = B(isSelected ? (live ? P.GoodSoft : P.AccentSoft) : P.PanelAlt);
        item.BorderBrush = B(isSelected ? (live ? P.GoodStroke : P.AccentStroke) : P.Stroke);
        if (isSelected)
        {
            item.Resources["ButtonBackgroundPointerOver"] = item.Background;
            item.Resources["ButtonBorderBrushPointerOver"] = item.BorderBrush;
        }
        AutomationProperties.SetName(item, node.Name);
        return item;
    }

    private static Control SignalBars(int quality, Color tone)
    {
        var bars = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        for (var level = 1; level <= 3; level++)
            bars.Children.Add(new Rectangle
            {
                Width = 3, Height = 3 + level * 3, RadiusX = 1, RadiusY = 1, VerticalAlignment = VerticalAlignment.Bottom,
                Fill = B(level <= quality ? tone : P.Track),
            });
        return bars;
    }

    private static Border CountryBadge(string country, double size) => new()
    {
        Width = size, Height = size, CornerRadius = new CornerRadius(size * 0.28), Background = B(P.AccentSoft),
        BorderBrush = B(P.Stroke), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = Countries.Code(country), FontFamily = Mono, FontWeight = FontWeight.SemiBold, FontSize = size * 0.36,
            Foreground = B(P.Accent), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        },
    };

    private static Grid Pair(Control main, Control aside)
    {
        var grid = new Grid { ColumnDefinitions = new("55*,45*"), ColumnSpacing = 10 };
        grid.Children.Add(main);
        Grid.SetColumn(aside, 1);
        grid.Children.Add(aside);
        return grid;
    }

    private static Grid Portrait(double width, double height, Color[] halo)
    {
        var art = new Grid { Width = width, Height = height, IsHitTestVisible = false };
        var ring = width - 14;
        art.Children.Add(new Ellipse
        {
            Width = ring + 10, Height = ring + 10, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, Fill = B(halo[2]), Opacity = 0.16,
        });
        art.Children.Add(new Ellipse
        {
            Width = ring, Height = ring, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Stroke = B(halo[2]), StrokeThickness = 1.5,
            Fill = new RadialGradientBrush
            {
                GradientStops = { new GradientStop(halo[0], 0), new GradientStop(halo[1], 1) },
            },
        });
        art.Children.Add(new Image
        {
            Name = "TaiMascot", Source = Tai.Value, Stretch = Stretch.Uniform,
            Width = width, Height = height, VerticalAlignment = VerticalAlignment.Center,
        });
        return art;
    }

    private static Border StateChip(string caption, Color color, Color fill) => new()
    {
        Background = B(fill), Padding = new Thickness(8, 3), CornerRadius = new CornerRadius(4),
        HorizontalAlignment = HorizontalAlignment.Left,
        Child = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5,
            Children =
            {
                new Ellipse { Width = 6, Height = 6, Fill = B(color), VerticalAlignment = VerticalAlignment.Center },
                Label(caption, 11, B(color), true),
            },
        },
    };

    private static Border Feedback(string message) => new()
    {
        Background = B(P.ErrorSoft), BorderBrush = B(P.ErrorStroke), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4), Padding = new Thickness(9, 6), Child = Label(message, 11.5, B(P.ErrorText)),
    };

    private const string ShieldPath = "M12 2 3 6v5c0 5.55 3.84 10.74 9 12 5.16-1.26 9-6.45 9-12V6l-9-4Zm-1.25 14.5-4-4 1.4-1.4 2.6 2.6 5-5 1.4 1.4-6.4 6.4Z";
    private const string RefreshPath = "M17.65 6.35A7.95 7.95 0 1 0 12 20v-2a6 6 0 1 1 4.22-10.27L13 11h7V4l-2.35 2.35Z";
    private const string GlobePath = "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20Zm6.92 6h-3a15.7 15.7 0 0 0-1.38-3.56A8 8 0 0 1 18.92 8ZM12 4c.83 1.2 1.48 2.55 1.9 4h-3.8A14 14 0 0 1 12 4ZM4.26 14a8 8 0 0 1 0-4h3.38a17 17 0 0 0 0 4H4.26Zm.82 2h3c.34 1.24.8 2.43 1.38 3.56A8 8 0 0 1 5.08 16Zm3-8h-3a8 8 0 0 1 4.38-3.56A15.7 15.7 0 0 0 8.08 8ZM12 20a14 14 0 0 1-1.9-4h3.8a14 14 0 0 1-1.9 4Zm2.36-6H9.64a15.2 15.2 0 0 1 0-4h4.72a15.2 15.2 0 0 1 0 4ZM16.36 14a17 17 0 0 0 0-4h3.38a8 8 0 0 1 0 4Zm2.56 2a8 8 0 0 1-4.38 3.56A15.7 15.7 0 0 0 15.92 16h3Z";
    private const string GearPath = "M10 2h4l.6 2.4 1.5.8 2.4-.7 2 3.5-1.7 1.8v1.7l1.7 1.8-2 3.5-2.4-.7-1.5.8-.6 2.4h-4l-.6-2.4-1.5-.8-2.4.7-2-3.5 1.7-1.8V9.8L3.5 8l2-3.5 2.4.7 1.5-.8L10 2Zm2 5.8a2.9 2.9 0 1 0 0 5.8 2.9 2.9 0 0 0 0-5.8Z";
    private const string HomePath = "M12 3 2 11.5l1.3 1.5L5 11.6V20h5v-5h4v5h5v-8.4l1.7 1.4 1.3-1.5L12 3Z";
    private const string SunPath = "M12 7a5 5 0 1 0 0 10 5 5 0 0 0 0-10Zm-1-6h2v3h-2V1Zm0 19h2v3h-2v-3ZM1 11h3v2H1v-2Zm19 0h3v2h-3v-2ZM4.2 5.6l1.4-1.4 2.1 2.1-1.4 1.4-2.1-2.1Zm12.1 12.1 1.4-1.4 2.1 2.1-1.4 1.4-2.1-2.1ZM4.2 18.4l2.1-2.1 1.4 1.4-2.1 2.1-1.4-1.4ZM16.3 6.3l2.1-2.1 1.4 1.4-2.1 2.1-1.4-1.4Z";
    private const string MoonPath = "M12.3 2a9.5 9.5 0 1 0 9.6 12.2A7.6 7.6 0 0 1 12.3 2Z";
    private const string MinimizePath = "M4 11h16v2H4Z";
    private const string ClosePath = "m6 4.6 6 6 6-6 1.4 1.4-6 6 6 6-1.4 1.4-6-6-6 6L4.6 18l6-6-6-6Z";
    private const string PowerPath = "M11 2h2v10h-2V2ZM7 4.2l1.2 1.6a7 7 0 1 0 7.6 0L17 4.2a9 9 0 1 1-10 0Z";
    private const string DevicesPath = "M4 5h16v10H4V5Zm-2-2v14h9v2H7v2h10v-2h-4v-2h9V3H2Z";
    private const string InfoPath = "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20Zm1 15h-2v-6h2v6Zm0-8h-2V7h2v2Z";
    private const string HeartPath = "M12 21 10.6 19.7C5.4 15 2 12 2 8.3 2 5.3 4.3 3 7.3 3c1.7 0 3.3.8 4.7 2.1C13.4 3.8 15 3 16.7 3 19.7 3 22 5.3 22 8.3c0 3.7-3.4 6.7-8.6 11.4L12 21Z";
    private const string LogoutPath = "M10 3H4v18h6v-2H6V5h4V3Zm6.6 4.4L15.2 8.8 17.4 11H9v2h8.4l-2.2 2.2 1.4 1.4L21.2 12l-4.6-4.6Z";
    private const string AppsPath = "M4 4h7v7H4V4Zm9 0h7v7h-7V4ZM4 13h7v7H4v-7Zm9 0h7v7h-7v-7Z";
    private const string PlusPath = "M11 4h2v7h7v2h-7v7h-2v-7H4v-2h7V4Z";
    private const string FolderPath = "M3 5h7l2 2h9v12H3V5Zm2 4v8h14V9H5Z";
    private const string SplitPath = "M14 4h6v6l-2.3-2.3-4.3 4.3-1.4-1.4 4.3-4.3L14 4ZM4 4h6L7.7 6.3 13 11.6V20h-2v-7.6L6.3 7.7 4 10V4Z";
    private const string ReportPath = "M12 2 1 21h22L12 2Zm1 16h-2v-2h2v2Zm0-4h-2v-4h2v4Z";
    private const string LogPath = "M6 2h9l5 5v15H6V2Zm8 1.5V8h4.5L14 3.5ZM8 12v2h8v-2H8Zm0 4v2h8v-2H8Z";

    private static PathIcon Glyph(string path, IBrush color, double size) => new()
    {
        Data = Geometry.Parse(path), Foreground = color, Width = size, Height = size,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    private Button HeaderButton(string path, string name, Func<Task> click)
    {
        var button = Button(Glyph(path, B(P.Accent), 14), click);
        button.Width = 30;
        button.Height = 28;
        button.MinHeight = 0;
        button.Padding = new Thickness(0);
        button.CornerRadius = new CornerRadius(4);
        button.Background = Brushes.Transparent;
        button.BorderBrush = Brushes.Transparent;
        button.Resources["ButtonBorderBrushPointerOver"] = Brushes.Transparent;
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        return button;
    }

    private Control DrawSettings()
    {
        var preferences = new StackPanel { Spacing = 8 };
        preferences.Children.Add(Label("Настройки", 17, B(P.Text), true));
        preferences.Children.Add(Section("Оформление"));
        preferences.Children.Add(ThemeSelector());
        preferences.Children.Add(MenuItem(GearPath, "Акцентный цвет", AccentDialog));
        preferences.Children.Add(Switch("Анимации интерфейса", HackerAppearance.Motion, HackerAppearance.SaveMotion));
        preferences.Children.Add(Section("Подключение"));
        if (OperatingSystem.IsWindows())
            preferences.Children.Add(Switch("Запускать вместе с Windows", Settings.AutoStartEnabled(),
                enabled => { if (OperatingSystem.IsWindows()) Settings.AutoStart(enabled); }));
        else
            preferences.Children.Add(Switch("Запускать при входе в систему", Settings.LinuxAutoStartEnabled,
                Settings.LinuxAutoStart));
        resume = File.Exists(Path.Combine(Settings.Data, "resume"));
        preferences.Children.Add(Switch("Автопереподключение", AutoReconnectSetting.Enabled, enabled =>
        {
            AutoReconnectSetting.Set(enabled);
            controller.AutoReconnect = enabled;
        }));
        preferences.Children.Add(Switch("Подключаться при запуске", resume, enabled =>
        {
            Directory.CreateDirectory(Settings.Data);
            resume = enabled;
            if (resume) File.WriteAllText(Path.Combine(Settings.Data, "resume"), "");
            else File.Delete(Path.Combine(Settings.Data, "resume"));
            SavePreferred(view.ConnectedServer);
        }));
        var version = Tech($"L0reVPN {AppVersion}", 10, B(P.Muted));
        var left = new Grid { RowDefinitions = new("*,Auto") };
        left.Children.Add(new ScrollViewer { Content = preferences, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Grid.SetRow(version, 1);
        left.Children.Add(version);

        var actions = new StackPanel { Spacing = 5 };
        actions.Children.Add(Label("Аккаунт", 17, B(P.Text), true));
        actions.Children.Add(AccountRow());
        var split = SplitTunnelList.Load().Count + SplitAppsList.Load().Count;
        actions.Children.Add(MenuItem(SplitPath, split == 0 ? "Раздельный туннель" : $"Раздельный туннель · {split}", () =>
        {
            screen = "split";
            Draw();
            return LoadRunningAsync();
        }));
        actions.Children.Add(MenuItem(ReportPath, "Сообщить о проблеме", ReportDialog));
        actions.Children.Add(MenuItem(DevicesPath, "Устройства", () => DoAsync(async () =>
        {
            var devices = await controller.DevicesAsync(lifetime.Token);
            await DeviceDialog(devices);
        })));
        actions.Children.Add(MenuItem(InfoPath, "Помощь и данные", () => MessageDialog("О сервисе",
            "Для помощи обратитесь к администратору сервиса. Соблюдайте применимое законодательство. " +
            "Мы храним данные аккаунта, устройства и события подключения для работы VPN. Содержимое трафика не сохраняется.")));
        actions.Children.Add(MenuItem(HeartPath, "От автора", () =>
        {
            screen = "author";
            Draw();
            return Task.CompletedTask;
        }));
        actions.Children.Add(MenuItem(LogoutPath, "Выйти из аккаунта", () => DoAsync(async () =>
        {
            SavePreferred(null);
            await controller.LogoutAsync(lifetime.Token);
        }), danger: true));
        return Pair(Card(left, 16), Card(new ScrollViewer { Content = actions }, 14));
    }

    private Control DrawSplit()
    {
        var sites = SplitTunnelList.Load();
        var programs = SplitAppsList.Load();
        var page = new Grid { RowDefinitions = new("Auto,*,Auto"), RowSpacing = 10 };

        var header = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 12 };
        var heading = Label("Раздельный туннель", 17, B(P.Text), true);
        heading.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(heading);
        var tabs = Segmented([
            ("apps", programs.Count == 0 ? "Программы" : $"Программы · {programs.Count}", AppsPath),
            ("sites", sites.Count == 0 ? "Сайты и IP" : $"Сайты и IP · {sites.Count}", GlobePath),
        ], splitTab, value =>
        {
            splitTab = value;
            Draw();
        });
        tabs.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(tabs, 1);
        header.Children.Add(tabs);
        var back = Button("← Настройки", () =>
        {
            screen = "settings";
            Draw();
            return Task.CompletedTask;
        });
        back.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(back, 2);
        header.Children.Add(back);
        page.Children.Add(header);

        var content = splitTab == "sites" ? SitesPane(sites) : ProgramsPane(programs);
        Grid.SetRow(content, 1);
        page.Children.Add(content);

        var footer = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 10 };
        var excluded = sites.Count + programs.Count;
        var note = Label(excluded > 0
            ? "Пока список не пуст, kill-switch выключен."
            : "Весь трафик идёт через VPN, kill-switch включён.", 11, B(excluded > 0 ? P.Warn : P.Muted));
        ToolTip.SetTip(note, "Изменения применяются при следующем подключении или по кнопке «Применить сейчас».");
        note.VerticalAlignment = VerticalAlignment.Center;
        footer.Children.Add(note);
        if (Connected)
        {
            var apply = Button("Применить сейчас", () => DoAsync(() => controller.ReconnectAsync(lifetime.Token)));
            apply.HorizontalAlignment = HorizontalAlignment.Right;
            AutomationProperties.SetName(apply, "Переподключиться и применить список");
            Grid.SetColumn(apply, 1);
            footer.Children.Add(apply);
        }
        Grid.SetRow(footer, 2);
        page.Children.Add(footer);
        return Card(page, 14);
    }

    private Control ProgramsPane(List<ExcludedProgram> programs)
    {
        var pane = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 10 };

        // Left: what already bypasses the VPN.
        var chosen = new Grid { RowDefinitions = new("Auto,*,Auto"), RowSpacing = 6 };
        var chosenTitle = Section("Мимо VPN");
        chosenTitle.Margin = new Thickness(0, 0, 0, 0);
        chosen.Children.Add(chosenTitle);
        Control chosenList;
        if (programs.Count == 0)
        {
            var empty = Label("Добавь программу справа: игру, лаунчер или отдельный браузер для госуслуг и банков.",
                12, B(P.Muted));
            empty.VerticalAlignment = VerticalAlignment.Center;
            empty.TextAlignment = TextAlignment.Center;
            chosenList = new Border
            {
                CornerRadius = new CornerRadius(4), BorderBrush = B(P.Stroke), BorderThickness = new Thickness(1),
                Padding = new Thickness(14), Child = empty,
            };
        }
        else
        {
            var list = new StackPanel { Spacing = 4 };
            foreach (var program in programs)
                list.Children.Add(ProgramRow(program, true, () =>
                {
                    programs.RemoveAll(item => string.Equals(item.Path, program.Path, StringComparison.OrdinalIgnoreCase));
                    return SaveProgramsAsync(programs);
                }));
            chosenList = new ScrollViewer { Content = list, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        }
        Grid.SetRow(chosenList, 1);
        chosen.Children.Add(chosenList);
        var hint = Label("Для игр из Steam или Epic добавь и сам лаунчер.", 10.5, B(P.Muted));
        ToolTip.SetTip(hint, "Всё, что запускает исключённая программа, тоже идёт мимо VPN.");
        Grid.SetRow(hint, 2);
        chosen.Children.Add(hint);
        pane.Children.Add(chosen);

        // Right: programs that are open now (search, refresh) and a file picker for anything else.
        var open = new Grid { RowDefinitions = new("Auto,Auto,*"), RowSpacing = 6 };
        var section = Section("Открытые программы");
        section.Margin = new Thickness(0);
        open.Children.Add(section);
        var tools = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 5 };
        var search = new TextBox { Watermark = "Поиск", Text = programFilter, MaxLength = 100 };
        StyleInput(search);
        search.MinHeight = 30;
        search.Padding = new Thickness(9, 4);
        tools.Children.Add(search);
        var refresh = Button(Glyph(RefreshPath, B(P.Accent), 13), LoadRunningAsync);
        var pick = Button(Glyph(FolderPath, B(P.Accent), 14), () => PickProgramAsync(programs));
        foreach (var (button, name, column) in new[] { (refresh, "Обновить список", 1),
            (pick, OperatingSystem.IsWindows() ? "Выбрать .exe-файл программы" : "Выбрать файл программы", 2) })
        {
            button.Width = 32;
            button.MinHeight = 30;
            button.Height = 30;
            button.Padding = new Thickness(0);
            button.CornerRadius = new CornerRadius(4);
            AutomationProperties.SetName(button, name);
            ToolTip.SetTip(button, name);
            Grid.SetColumn(button, column);
            tools.Children.Add(button);
        }
        Grid.SetRow(tools, 1);
        open.Children.Add(tools);
        var candidates = new StackPanel { Spacing = 4 };
        void Fill()
        {
            candidates.Children.Clear();
            if (running is null)
            {
                candidates.Children.Add(Label("Ищу открытые программы…", 12, B(P.Muted)));
                return;
            }
            var shown = running.Where(program =>
                    !programs.Any(item => string.Equals(item.Path, program.Path, StringComparison.OrdinalIgnoreCase)) &&
                    (programFilter.Length == 0 || program.Name.Contains(programFilter, StringComparison.CurrentCultureIgnoreCase) ||
                     program.Path.Contains(programFilter, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (shown.Count == 0) candidates.Children.Add(Label(running.Count == 0
                ? "Открытых программ не найдено. Запусти игру и обнови список или выбери файл кнопкой с папкой."
                : "Ничего не найдено.", 12, B(P.Muted)));
            foreach (var program in shown)
                candidates.Children.Add(ProgramRow(program, false, () =>
                {
                    if (programs.Count >= SplitAppsList.MaxPrograms) return Task.CompletedTask;
                    programs.Add(program);
                    return SaveProgramsAsync(programs);
                }));
        }
        Fill();
        search.TextChanged += (_, _) =>
        {
            programFilter = search.Text?.Trim() ?? "";
            Fill();
        };
        var candidateScroll = new ScrollViewer { Content = candidates, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(candidateScroll, 2);
        open.Children.Add(candidateScroll);
        Grid.SetColumn(open, 1);
        pane.Children.Add(open);
        return pane;
    }

    private Control ProgramRow(ExcludedProgram program, bool chosen, Func<Task> action)
    {
        var row = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 8 };
        Control icon = RunningPrograms.Icon(program.Path) is { } bitmap
            ? new Image { Source = bitmap, Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center }
            : new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(6), Background = B(P.AccentSoft),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = program.Name.Length > 0 ? char.ToUpperInvariant(program.Name[0]).ToString() : "?",
                    FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = B(P.Accent),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
        row.Children.Add(icon);
        var name = Label(program.Name, 12.5, B(P.Text), true);
        name.TextWrapping = TextWrapping.NoWrap;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var path = Label(program.Path, 10, B(P.Muted));
        path.TextWrapping = TextWrapping.NoWrap;
        path.TextTrimming = TextTrimming.PrefixCharacterEllipsis;
        var text = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center, Children = { name, path } };
        ToolTip.SetTip(text, program.Path);
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        var button = Button(Glyph(chosen ? ClosePath : PlusPath, B(chosen ? P.Muted : P.Accent), chosen ? 10 : 12), action);
        button.Width = 26;
        button.Height = 26;
        button.MinHeight = 0;
        button.Padding = new Thickness(0);
        button.CornerRadius = new CornerRadius(4);
        if (chosen)
        {
            button.Background = Brushes.Transparent;
            button.BorderBrush = Brushes.Transparent;
        }
        AutomationProperties.SetName(button, (chosen ? "Убрать " : "Добавить ") + program.Name);
        Grid.SetColumn(button, 2);
        row.Children.Add(button);
        return new Border
        {
            Padding = new Thickness(7, 3), CornerRadius = new CornerRadius(4), Child = row,
            Background = B(chosen ? P.AccentSoft : P.PanelAlt), BorderBrush = B(P.Stroke), BorderThickness = new Thickness(1),
        };
    }

    private Control SitesPane(List<string> entries)
    {
        var pane = new Grid { RowDefinitions = new("Auto,Auto,*"), RowSpacing = 8 };
        var intro = Label("Сайты, IP-адреса и подсети из списка открываются напрямую, мимо VPN.", 12, B(P.Muted));
        pane.Children.Add(intro);
        var input = new TextBox { Watermark = "сайт.ru, 1.2.3.4 или 10.0.0.0/8", MaxLength = 300 };
        StyleInput(input);
        var problem = Label("", 11.5, B(P.ErrorText));
        problem.IsVisible = false;
        async Task AddAsync()
        {
            var entry = SplitTunnel.Normalize(input.Text);
            problem.IsVisible = true;
            if (entry is null) problem.Text = "Не похоже на сайт или IP-адрес. Пример: gosuslugi.ru или 192.168.1.0/24";
            else if (entries.Contains(entry)) problem.Text = "Уже в списке.";
            else if (entries.Count >= SplitTunnel.MaxEntries) problem.Text = $"Не больше {SplitTunnel.MaxEntries} записей.";
            else
            {
                entries.Add(entry);
                await SaveSplitAsync(entries);
            }
        }
        input.KeyDown += async (_, args) =>
        {
            if (args.Key != Avalonia.Input.Key.Enter) return;
            args.Handled = true;
            await AddAsync();
        };
        var add = Button("Добавить", AddAsync, true);
        add.MinHeight = 34;
        add.HorizontalAlignment = HorizontalAlignment.Right;
        var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
        row.Children.Add(input);
        Grid.SetColumn(add, 1);
        row.Children.Add(add);
        var form = new StackPanel { Spacing = 5, Children = { row, problem } };
        Grid.SetRow(form, 1);
        pane.Children.Add(form);

        Control list;
        if (entries.Count == 0)
        {
            var empty = Label("Список пуст. Сайты с CDN могут частично идти через VPN — для них надёжнее исключить браузер.",
                12, B(P.Muted));
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            empty.VerticalAlignment = VerticalAlignment.Center;
            empty.TextAlignment = TextAlignment.Center;
            list = empty;
        }
        else
        {
            var chips = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var entry in entries)
            {
                var remove = Button(Glyph(ClosePath, B(P.Muted), 9), () =>
                {
                    entries.Remove(entry);
                    return SaveSplitAsync(entries);
                });
                remove.Width = 22;
                remove.Height = 22;
                remove.MinHeight = 0;
                remove.Padding = new Thickness(0);
                remove.CornerRadius = new CornerRadius(4);
                remove.Background = Brushes.Transparent;
                remove.BorderBrush = Brushes.Transparent;
                AutomationProperties.SetName(remove, "Убрать " + entry);
                var text = Tech(entry, 11.5, B(P.Text));
                text.VerticalAlignment = VerticalAlignment.Center;
                text.TextWrapping = TextWrapping.NoWrap;
                chips.Children.Add(new Border
                {
                    Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(10, 3, 3, 3), CornerRadius = new CornerRadius(4),
                    Background = B(P.AccentSoft), BorderBrush = B(P.Stroke), BorderThickness = new Thickness(1),
                    Child = new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 4,
                        Children = { Glyph(SplitTunnel.IsDomain(entry) ? GlobePath : SplitPath, B(P.Accent), 12), text, remove },
                    },
                });
            }
            list = new ScrollViewer { Content = chips, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        }
        Grid.SetRow(list, 2);
        pane.Children.Add(list);
        return pane;
    }

    private async Task LoadRunningAsync()
    {
        running = null;
        if (screen == "split") Draw();
        var found = await Task.Run(RunningPrograms.List);
        running = found;
        if (screen == "split" && splitTab == "apps") Draw();
    }

    private async Task PickProgramAsync(List<ExcludedProgram> programs)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = "Программа, которая пойдёт мимо VPN",
            AllowMultiple = false,
            FileTypeFilter = OperatingSystem.IsWindows()
                ? [new Avalonia.Platform.Storage.FilePickerFileType("Программы") { Patterns = ["*.exe"] }]
                : null,
        });
        if (files.Count == 0 || Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(files[0]) is not { } path) return;
        if (!SplitAppsList.Valid(path))
        {
            await MessageDialog("Раздельный туннель", OperatingSystem.IsWindows()
                ? "Выбери файл программы с расширением .exe на локальном диске."
                : "Выбери исполняемый файл программы.");
            return;
        }
        if (programs.Any(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase))) return;
        programs.Add(new ExcludedProgram(path, RunningPrograms.DisplayName(path)));
        await SaveProgramsAsync(programs);
    }

    private Task SaveProgramsAsync(List<ExcludedProgram> programs)
    {
        try { SplitAppsList.Save(programs); }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            return MessageDialog("Раздельный туннель", "Не удалось сохранить список: нет доступа к папке настроек.");
        }
        Draw();
        return Task.CompletedTask;
    }

    /// <summary>A pill-shaped tab switch, like the theme selector.</summary>
    private Border Segmented(IReadOnlyList<(string Value, string Caption, string Icon)> options, string current, Action<string> pick)
    {
        var track = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        foreach (var (value, caption, icon) in options)
        {
            var selected = value == current;
            var ink = B(selected ? P.Accent : P.Muted);
            var option = Button(new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                Children = { Glyph(icon, ink, 12), Label(caption, 12, ink, selected) },
            }, () =>
            {
                pick(value);
                return Task.CompletedTask;
            });
            option.MinHeight = 28;
            option.Padding = new Thickness(10, 3);
            option.CornerRadius = new CornerRadius(4);
            option.Background = selected ? B(P.Panel) : Brushes.Transparent;
            option.BorderBrush = selected ? B(P.AccentStroke) : Brushes.Transparent;
            option.HorizontalAlignment = HorizontalAlignment.Left;
            AutomationProperties.SetName(option, caption);
            track.Children.Add(option);
        }
        return new Border
        {
            Padding = new Thickness(3), CornerRadius = new CornerRadius(4), Background = B(P.Light ? P.PanelAlt : P.Bg),
            BorderBrush = B(P.Stroke), BorderThickness = new Thickness(1), Child = track,
        };
    }

    private Task SaveSplitAsync(List<string> entries)
    {
        try { SplitTunnelList.Save(entries); }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            return MessageDialog("Раздельный туннель", "Не удалось сохранить список: нет доступа к папке настроек.");
        }
        Draw();
        return Task.CompletedTask;
    }

    private async Task ReportDialog()
    {
        var dialog = Dialog("Сообщить о проблеме");
        dialog.Height = 430;
        var body = (StackPanel)((ScrollViewer)dialog.Content!).Content!;
        body.Children.Add(Label("Отчёт уйдёт администратору в Telegram: состояние VPN, версия приложения, серверы и " +
            "журнал ошибок. Пароли, ключи и список раздельного туннеля не отправляются.", 12.5, B(P.Muted)));
        var comment = new TextBox
        {
            Watermark = "Что случилось? Например: не открывается Discord", AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, MaxLength = 1000, Height = 96,
        };
        StyleInput(comment);
        comment.VerticalContentAlignment = VerticalAlignment.Top;
        body.Children.Add(comment);
        var status = Label("", 12.5, B(P.Text));
        status.IsVisible = false;
        body.Children.Add(status);
        using var sending = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        dialog.Closed += (_, _) => sending.Cancel();
        Button send = null!;
        send = Button("Отправить", async () =>
        {
            send.IsEnabled = false;
            status.IsVisible = true;
            status.Foreground = B(P.Text);
            status.Text = "Собираю данные и отправляю…";
            try
            {
                var details = await ProblemReport.BuildAsync(controller.Current, sending.Token);
                await controller.SendReportAsync(comment.Text, details, sending.Token);
                status.Foreground = B(P.Good);
                status.Text = "Отправлено. Администратор получит отчёт в Telegram.";
                comment.Text = "";
            }
            catch (ApiFailure failure) when (failure.Code == 429)
            {
                status.Foreground = B(P.Warn);
                status.Text = "Слишком много отчётов. Попробуй позже.";
                send.IsEnabled = true;
            }
            catch (Exception failure) when (failure is IOException or HttpRequestException or OperationCanceledException)
            {
                if (sending.IsCancellationRequested) return;
                status.Foreground = B(P.Warn);
                status.Text = "Не удалось отправить: сервер L0reVPN недоступен. Напиши администратору напрямую.";
                send.IsEnabled = true;
            }
        }, true);
        send.IsEnabled = view.Account is not null;
        body.Children.Add(send);
        if (OperatingSystem.IsWindows()) body.Children.Add(Button("Открыть журнал сбоев", OpenFailureLog));
        body.Children.Add(Button("Закрыть", () => { dialog.Close(); return Task.CompletedTask; }));
        await dialog.ShowDialog(this);
    }

    private Control AccountRow()
    {
        var login = view.Account!.Login;
        var vip = view.Subscription is { Active: true, ExpiresAt: { } until }
            ? $"VIP до {until.ToLocalTime():dd.MM.yyyy}" : view.Subscription?.Active == true ? "VIP активен" : "Без VIP";
        var avatar = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(17), Background = B(P.AccentSoft),
            BorderBrush = B(P.AccentStroke), BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = login.Length > 0 ? char.ToUpperInvariant(login[0]).ToString() : "?", FontWeight = FontWeight.SemiBold,
                FontSize = 15, Foreground = B(P.Accent), HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var name = Tech(login, 13, B(P.Text), true);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.TextWrapping = TextWrapping.NoWrap;
        var text = new StackPanel
        {
            Spacing = 1, VerticalAlignment = VerticalAlignment.Center,
            Children = { name, Label(vip, 11, B(view.Subscription?.Active == true ? P.Good : P.Muted)) },
        };
        var row = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 10, Margin = new Thickness(0, 2, 0, 4) };
        row.Children.Add(avatar);
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        return row;
    }

    private static TextBlock Section(string title)
    {
        var label = Label(title.ToUpperInvariant(), 10, B(P.Muted), true);
        label.LetterSpacing = 0.6;
        label.Margin = new Thickness(0, 6, 0, 0);
        return label;
    }

    private Control ThemeSelector()
    {
        var track = new Grid { ColumnDefinitions = new("*,*,*"), ColumnSpacing = 3 };
        (string Value, string Caption, string Icon)[] options =
        [
            (ThemeChoice.DarkMode, "Тёмная", MoonPath),
            (ThemeChoice.LightMode, "Светлая", SunPath),
            (ThemeChoice.SystemMode, "Системная", DevicesPath),
        ];
        for (var index = 0; index < options.Length; index++)
        {
            var (value, caption, icon) = options[index];
            var current = theme == value;
            var ink = B(current ? P.Accent : P.Muted);
            var option = Button(new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                Children = { Glyph(icon, ink, 12), Label(caption, 12, ink, current) },
            }, () =>
            {
                ChangeTheme(value);
                return Task.CompletedTask;
            });
            option.MinHeight = 32;
            option.Padding = new Thickness(4, 4);
            option.CornerRadius = new CornerRadius(4);
            option.Background = current ? B(P.Panel) : Brushes.Transparent;
            option.BorderBrush = current ? B(P.AccentStroke) : Brushes.Transparent;
            AutomationProperties.SetName(option, $"Тема: {caption}");
            Grid.SetColumn(option, index);
            track.Children.Add(option);
        }
        return new Border
        {
            Padding = new Thickness(3), CornerRadius = new CornerRadius(4), Background = B(P.Light ? P.PanelAlt : P.Bg),
            BorderBrush = B(P.Stroke), BorderThickness = new Thickness(1), Child = track,
        };
    }

    private async Task AccentDialog()
    {
        var dialog = Dialog("Акцентный цвет");
        dialog.Height = 520;
        var panel = (StackPanel)((ScrollViewer)dialog.Content!).Content!;
        var chosen = HackerAppearance.LoadAccent() ?? P.Accent;
        var preview = new Border { Height = 36, Background = B(chosen), CornerRadius = new CornerRadius(4) };
        var hex = new TextBox { Text = $"#{chosen.R:X2}{chosen.G:X2}{chosen.B:X2}", MaxLength = 7 };
        StyleInput(hex);
        var wheel = new AccentWheel { Width = 220, Height = 220, HorizontalAlignment = HorizontalAlignment.Center };
        wheel.Picked += color => { chosen = color; hex.Text = $"#{color.R:X2}{color.G:X2}{color.B:X2}"; };
        hex.TextChanged += (_, _) =>
        {
            if (hex.Text is { Length: 7 } value && Color.TryParse(value, out var color))
            { chosen = color; preview.Background = B(color); }
        };
        panel.Children.Add(wheel);
        panel.Children.Add(hex);
        panel.Children.Add(preview);
        var presets = new WrapPanel();
        foreach (var value in new[] { "#42E8A0", "#35CFEA", "#AD91FF", "#FF637D", "#F5BC62", "#B6C5CD" })
        {
            var preset = Button(value, () => { hex.Text = value; return Task.CompletedTask; });
            preset.Margin = new Thickness(0, 0, 4, 4);
            presets.Children.Add(preset);
        }
        panel.Children.Add(presets);
        panel.Children.Add(Button("Применить", () =>
        {
            HackerAppearance.SaveAccent(chosen); ApplyTheme(theme); dialog.Close(); return Task.CompletedTask;
        }, true));
        panel.Children.Add(Button("По умолчанию", () =>
        {
            HackerAppearance.SaveAccent(null); ApplyTheme(theme); dialog.Close(); return Task.CompletedTask;
        }));
        await dialog.ShowDialog(this);
    }

    private static Control Switch(string caption, bool value, Action<bool> changed)
    {
        var toggle = new ToggleSwitch
        {
            IsChecked = value, OnContent = null, OffContent = null, MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
        };
        toggle.Resources["ToggleSwitchFillOn"] = B(P.Primary);
        toggle.Resources["ToggleSwitchFillOnPointerOver"] = B(P.PrimaryHover);
        toggle.Resources["ToggleSwitchFillOnPressed"] = B(P.PrimaryPressed);
        toggle.Resources["ToggleSwitchKnobFillOn"] = B(P.PrimaryInk);
        toggle.Resources["ToggleSwitchKnobFillOnPointerOver"] = B(P.PrimaryInk);
        toggle.Resources["ToggleSwitchKnobFillOnPressed"] = B(P.PrimaryInk);
        toggle.Resources["ToggleSwitchFillOff"] = B(P.Light ? P.PanelAlt : P.Bg);
        toggle.Resources["ToggleSwitchFillOffPointerOver"] = B(P.ButtonHover);
        toggle.Resources["ToggleSwitchStrokeOff"] = B(P.AccentStroke);
        toggle.Resources["ToggleSwitchStrokeOffPointerOver"] = B(P.Accent);
        toggle.Resources["ToggleSwitchKnobFillOff"] = B(P.Muted);
        toggle.Resources["ToggleSwitchKnobFillOffPointerOver"] = B(P.Accent);
        toggle.IsCheckedChanged += (_, _) => changed(toggle.IsChecked == true);
        AutomationProperties.SetName(toggle, caption);
        var text = Label(caption, 12.5, B(P.Text));
        text.VerticalAlignment = VerticalAlignment.Center;
        var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, MinHeight = 32 };
        row.Children.Add(text);
        Grid.SetColumn(toggle, 1);
        row.Children.Add(toggle);
        return row;
    }

    private Button MenuItem(string icon, string caption, Func<Task> click, bool danger = false)
    {
        var tone = B(danger ? P.ErrorText : P.Text);
        var content = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 10 };
        content.Children.Add(Glyph(icon, B(danger ? P.ErrorText : P.Accent), 15));
        var text = Label(caption, 13, tone, true);
        text.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(text, 1);
        content.Children.Add(text);
        if (!danger)
        {
            var chevron = Label("›", 16, B(P.Muted));
            chevron.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(chevron, 2);
            content.Children.Add(chevron);
        }
        var button = Button(content, click);
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Padding = new Thickness(11, 4);
        button.MinHeight = 33;
        button.CornerRadius = new CornerRadius(4);
        button.Background = B(P.PanelAlt);
        AutomationProperties.SetName(button, caption);
        return button;
    }

    private async Task OpenFailureLog()
    {
        if (!File.Exists(FailureLog.FilePath))
        {
            await MessageDialog("Журнал сбоев", "Ошибок пока не записано. Журнал появится после первого сбоя.");
            return;
        }
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"))
            { UseShellExecute = false };
            start.ArgumentList.Add(FailureLog.FilePath);
            using var editor = System.Diagnostics.Process.Start(start);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            await MessageDialog("Журнал сбоев", @"Открой файл через Win + R — %LOCALAPPDATA%\L0reVPN\failures.log");
        }
    }

    internal Control DrawAuthor()
    {
        var note = new StackPanel { Spacing = 12, Margin = new Thickness(0, 0, 8, 0) };
        var header = new DockPanel();
        var back = Button("← Настройки", () =>
        {
            screen = "settings";
            Draw();
            return Task.CompletedTask;
        });
        back.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(back, Dock.Right);
        header.Children.Add(back);
        var heading = Label("От автора", 19, B(P.Text), true);
        heading.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(heading);
        note.Children.Add(header);
        using var stream = typeof(MainWindow).Assembly.GetManifestResourceStream("L0reVPN.Author.txt")!;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
            if (!string.IsNullOrWhiteSpace(line))
            {
                var paragraph = Label(line, 14.5, B(P.Text));
                paragraph.LineHeight = 22;
                note.Children.Add(paragraph);
            }
        note.Children.Add(Label("— Emptyroom", 14, B(P.Accent), true));
        return Card(new ScrollViewer { Content = note }, 18);
    }

    private async Task DeviceDialog(ClientDevice[] devices)
    {
        var dialog = Dialog("Устройства");
        var body = (StackPanel)((ScrollViewer)dialog.Content!).Content!;
        foreach (var device in devices)
        {
            var revoked = device.RevokedAt.HasValue;
            var row = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 10 };
            row.Children.Add(Glyph(DevicesPath, B(revoked ? P.Muted : P.Accent), 16));
            var name = Label(device.DeviceName + (revoked ? " · отозвано" : ""), 13.5, B(revoked ? P.Muted : P.Text), !revoked);
            name.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(name, 1);
            row.Children.Add(name);
            if (!revoked)
            {
                var revoke = Button("Отозвать", async () =>
                {
                    await controller.RevokeAsync(device.Id, lifetime.Token);
                    dialog.Close();
                });
                revoke.HorizontalAlignment = HorizontalAlignment.Right;
                revoke.Foreground = B(P.ErrorText);
                revoke.Resources["ButtonForegroundPointerOver"] = revoke.Foreground;
                AutomationProperties.SetName(revoke, "Отозвать " + device.DeviceName);
                Grid.SetColumn(revoke, 2);
                row.Children.Add(revoke);
            }
            body.Children.Add(new Border
            {
                Padding = new Thickness(10, 6), CornerRadius = new CornerRadius(4), Background = B(P.Panel),
                BorderBrush = B(P.Stroke), BorderThickness = new Thickness(1), Child = row, MinHeight = 44,
            });
        }
        if (devices.Length == 0) body.Children.Add(Label("Устройств пока нет.", 14, B(P.Muted)));
        body.Children.Add(Button("Закрыть", () => { dialog.Close(); return Task.CompletedTask; }));
        await dialog.ShowDialog(this);
    }

    private Task MessageDialog(string title, string message)
    {
        var dialog = Dialog(title);
        var body = (StackPanel)((ScrollViewer)dialog.Content!).Content!;
        var text = Label(message, 14.5, B(P.Text));
        text.LineHeight = 22;
        body.Children.Add(text);
        body.Children.Add(Button("Закрыть", () => { dialog.Close(); return Task.CompletedTask; }));
        return dialog.ShowDialog(this);
    }

    private static Window Dialog(string title)
    {
        var heading = Label(title, 18, B(P.Text), true);
        return new Window
        {
            Title = title, Width = 430, Height = 410, Background = B(P.Bg), RequestedThemeVariant = P.Variant,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = false,
            Content = new ScrollViewer
            {
                Content = new StackPanel { Margin = new Thickness(20, 18), Spacing = 10, Children = { heading } },
            },
        };
    }

    private Guid? LoadPreferred()
    {
        var target = Path.Combine(Settings.Data, "preferred");
        return File.Exists(Path.Combine(Settings.Data, "resume")) && File.Exists(target) &&
            Guid.TryParse(File.ReadAllText(target), out var node) ? node : null;
    }

    private static void SavePreferred(Guid? server)
    {
        var target = Path.Combine(Settings.Data, "preferred");
        if (server is not null && File.Exists(Path.Combine(Settings.Data, "resume")))
            File.WriteAllText(target, server.ToString());
        else if (File.Exists(target))
            File.Delete(target);
    }

    private async Task DoAsync(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        TrayMenuChanged?.Invoke();
        try { await action(); view = controller.Current; }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or OperationCanceledException)
        { view = controller.Current with { Message = "Не удалось выполнить операцию." }; }
        finally
        {
            busy = false;
            Draw();
        }
    }

    private Button Button(object content, Func<Task> click, bool primary = false)
    {
        var button = new Button
        {
            Content = content, IsEnabled = !busy, CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12, 6), MinHeight = 34, BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
            Background = B(P.Button), BorderBrush = B(P.Stroke), Foreground = B(P.Text),
        };
        button.Resources["ButtonBackgroundPointerOver"] = B(P.ButtonHover);
        button.Resources["ButtonBorderBrushPointerOver"] = B(P.StrokeStrong);
        button.Resources["ButtonForegroundPointerOver"] = button.Foreground;
        button.Resources["ButtonBackgroundPressed"] = B(P.ButtonPressed);
        button.Resources["ButtonBorderBrushPressed"] = B(P.StrokeStrong);
        button.Resources["ButtonForegroundPressed"] = button.Foreground;
        button.Resources["ButtonBackgroundDisabled"] = B(P.Button);
        button.Resources["ButtonBorderBrushDisabled"] = B(P.Stroke);
        button.Resources["ButtonForegroundDisabled"] = B(P.Muted);
        if (primary)
        {
            button.Background = B(P.Primary);
            button.BorderBrush = B(P.Primary);
            button.Foreground = B(P.PrimaryInk);
            button.FontWeight = FontWeight.SemiBold;
            button.MinHeight = 40;
            button.Resources["ButtonBackgroundPointerOver"] = B(P.PrimaryHover);
            button.Resources["ButtonBorderBrushPointerOver"] = B(P.PrimaryHover);
            button.Resources["ButtonForegroundPointerOver"] = button.Foreground;
            button.Resources["ButtonBackgroundPressed"] = B(P.PrimaryPressed);
            button.Resources["ButtonBorderBrushPressed"] = B(P.PrimaryPressed);
            button.Resources["ButtonForegroundPressed"] = button.Foreground;
            button.Resources["ButtonBackgroundDisabled"] = B(P.Light ? P.GoodSoft : P.GoodSoft);
            button.Resources["ButtonBorderBrushDisabled"] = B(P.GoodStroke);
            button.Resources["ButtonForegroundDisabled"] = B(P.Light ? P.Good : P.Muted);
        }
        if (HackerAppearance.Motion) PageMotion.BindButton(button);
        button.Click += async (_, _) => await click();
        return button;
    }

    private static IBrush B(Color color) => new SolidColorBrush(color);

    private static TextBlock Label(string value, double size, IBrush color, bool weight = false) => new()
    {
        Text = value, FontSize = size, Foreground = color, TextWrapping = TextWrapping.Wrap,
        FontWeight = weight ? FontWeight.SemiBold : FontWeight.Normal,
    };

    private static TextBlock Tech(string value, double size, IBrush color, bool weight = false)
    {
        var label = Label(value, size, color, weight);
        label.FontFamily = Mono;
        return label;
    }

    private static Control Field(string title, TextBox input)
    {
        StyleInput(input);
        return new StackPanel
        {
            Spacing = 4, Children = { Label(title, 11.5, B(P.Muted), true), input },
        };
    }

    private static void StyleInput(TextBox input)
    {
        input.MinHeight = 34;
        input.Padding = new Thickness(10, 6);
        input.CornerRadius = new CornerRadius(4);
        input.Background = B(P.Input);
        input.BorderBrush = B(P.Stroke);
        input.Foreground = B(P.Text);
        input.Resources["TextControlBackground"] = B(P.Input);
        input.Resources["TextControlBackgroundPointerOver"] = B(P.Input);
        input.Resources["TextControlBackgroundFocused"] = B(P.Input);
        input.Resources["TextControlBorderBrush"] = B(P.Stroke);
        input.Resources["TextControlBorderBrushPointerOver"] = B(P.StrokeStrong);
        input.Resources["TextControlBorderBrushFocused"] = B(P.AccentStroke);
        input.Resources["TextControlForeground"] = B(P.Text);
        input.Resources["TextControlForegroundPointerOver"] = B(P.Text);
        input.Resources["TextControlForegroundFocused"] = B(P.Text);
        input.Resources["TextControlPlaceholderForeground"] = B(P.Muted);
        input.Resources["TextControlPlaceholderForegroundPointerOver"] = B(P.Muted);
        input.Resources["TextControlPlaceholderForegroundFocused"] = B(P.Muted);
        input.Resources["TextControlSelectionHighlightColor"] = B(P.AccentStroke);
    }

    private static Border Card(Control content, double padding = 22) => new()
    {
        Child = content, Background = B(P.Panel), BorderBrush = B(P.Stroke), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4), Padding = new Thickness(padding),
    };

    /// <summary>The highlighted card with the mascot: a soft diagonal gradient over the panel colour.</summary>
    private static Border Hero(Control content, double padding)
    {
        var card = Card(content, padding);
        card.Background = B(P.Panel);
        card.BorderBrush = B(P.HeroStroke);
        return card;
    }
}
