using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Notifications;
using Avalonia.Layout;
using Avalonia.Automation;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LoreVpn.Core;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;

namespace LoreVpn.App;

internal sealed class MainWindow : Window
{
    private static readonly IBrush BackgroundColor = Brush.Parse("#13111B");
    private static readonly IBrush PanelColor = Brush.Parse("#1D1929");
    private static readonly IBrush PanelStroke = Brush.Parse("#342B45");
    private static readonly IBrush TextColor = Brush.Parse("#F6F0FC");
    private static readonly IBrush Muted = Brush.Parse("#BEB1CD");
    private static readonly IBrush Lavender = Brush.Parse("#D9C5FF");
    private static readonly IBrush Mint = Brush.Parse("#B5E5C5");
    private static readonly IBrush Warning = Brush.Parse("#F3C3A8");
    private static readonly IBrush ErrorColor = Brush.Parse("#FFD0DE");
    private static readonly Lazy<Bitmap> Tai = new(() =>
    {
        using var stream = typeof(MainWindow).Assembly.GetManifestResourceStream("L0reVPN.Tai.webp")
            ?? throw new InvalidOperationException("Tai artwork is missing.");
        return new Bitmap(stream);
    });
    private static readonly FontFamily Mono = new("avares://LoreVpn/Fonts#JetBrains Mono");
    private static readonly IBrush ActiveInk = Brush.Parse("#151023");
    private static readonly IBrush HoverSurface = Brush.Parse("#302741");
    private static readonly IBrush ActiveBorder = Brush.Parse("#7862A3");
    private static readonly IBrush MeterSurface = Brush.Parse("#1A1526");

    private readonly VpnController controller;
    private readonly WindowNotificationManager notices;
    private VpnStage lastNotice;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(25) };
    private readonly ContentControl body = new() { Margin = new Thickness(12, 9, 12, 12) };
    private readonly DispatcherTimer countdown = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly Button settingsButton;
    private ScrollViewer? serverScroll;
    private TextBlock? remainingText;
    private TextBlock? expiryText;
    private Border? subscriptionFill;
    private Grid? subscriptionTrack;
    private readonly CancellationTokenSource lifetime = new();
    private ClientView view = new();
    private Guid? selected;
    private string screen = "home";
    private string address;
    private string login = "";
    private bool busy;
    private bool allowClose;
    private bool tickRunning;
    private bool resume;

    public MainWindow(VpnController controller)
    {
        this.controller = controller;
        address = Settings.Origin;
        Title = "L0reVPN";
        Width = MinWidth = MaxWidth = 700;
        Height = MinHeight = MaxHeight = 400;
        CanResize = false;
        SystemDecorations = SystemDecorations.None;
        Background = BackgroundColor;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        settingsButton = HeaderButton(GearPath, "Настройки", () =>
        {
            screen = screen == "settings" ? "home" : "settings";
            Draw();
            return Task.CompletedTask;
        });
        var frame = new Grid { RowDefinitions = new("43,*") };
        frame.Children.Add(TopBar());
        Grid.SetRow(body, 1);
        frame.Children.Add(body);
        Content = new Border
        {
            Background = BackgroundColor, BorderBrush = PanelStroke, BorderThickness = new Thickness(1), Child = frame,
        };
        notices = new WindowNotificationManager(this) { MaxItems = 2 };
        Closing += async (_, args) =>
        {
            if (allowClose) return;
            args.Cancel = true;
            await HideToTrayAsync();
        };
        countdown.Tick += (_, _) => UpdateSubscription();
        controller.Changed += update => Dispatcher.UIThread.Post(() =>
        {
            view = update;
            if (update.Account is null) screen = "home";
            if (update.ConnectedServer.HasValue) selected = update.ConnectedServer;
            if (!busy && update.Account is null && update.Message is null) return;
            Draw();
        });
        timer.Tick += async (_, _) =>
        {
            if (busy || tickRunning || view.Account is null) return;
            tickRunning = true;
            try { await controller.TickAsync(lifetime.Token); }
            finally { tickRunning = false; }
        };
        Opened += async (_, _) =>
        {
            if (timer.IsEnabled) return;
            timer.Start();
            countdown.Start();
            await DoAsync(async () =>
            {
                await controller.RestoreAsync(address, lifetime.Token);
                view = controller.Current;
                if (view.Account is not null && LoadPreferred() is { } node &&
                    view.Nodes?.Any(candidate => candidate.Id == node && candidate.Status == "online") == true)
                    await controller.ConnectAsync(node, lifetime.Token);
            });
        };
        Draw();
    }

    public event Action? TrayMenuChanged;

    public bool CanToggle => !busy && !IsConnecting &&
        (view.Stage == VpnStage.Connected || CanConnect);
    public bool Connected => view.Stage == VpnStage.Connected;
    private bool IsConnecting => view.Stage is VpnStage.Connecting or VpnStage.Disconnecting or VpnStage.Reconnecting;
    private bool CanConnect => view.Subscription?.Active == true &&
        view.Nodes?.Any(node => node.Id == selected && node.Status == "online") == true;

    public async Task HideToTrayAsync()
    {
        if (OperatingSystem.IsWindows() || await LinuxTray.IsAvailableAsync()) Hide();
        else WindowState = WindowState.Minimized;
    }

    private bool updateCheckRunning;
    private string? postponedUpdate;

    public async Task CheckWindowsUpdateAsync()
    {
        if (updateCheckRunning) return;
        updateCheckRunning = true;
        try { await CheckWindowsUpdateOnceAsync(); }
        finally { updateCheckRunning = false; }
    }

    private async Task CheckWindowsUpdateOnceAsync()
    {
        var linux = OperatingSystem.IsLinux();
        var updater = new WindowsUpdater();
        var linuxUpdater = new LinuxUpdater();
        WindowsUpdater.Release? release;
        try { release = linux ? await linuxUpdater.CheckAsync(lifetime.Token) : await updater.CheckAsync(lifetime.Token); }
        catch (Exception problem) when (problem is HttpRequestException or IOException or
            OperationCanceledException or InvalidDataException or FormatException or System.Text.Json.JsonException or
            System.Security.Cryptography.CryptographicException)
        {
            if (!lifetime.IsCancellationRequested) FailureLog.Write(FailureStage.UpdateCheck, problem);
            return;
        }
        if (release is null || lifetime.IsCancellationRequested || release.Version == postponedUpdate) return;

        RestoreFromTray();
        var dialog = Dialog("Обновление L0reVPN");
        dialog.Height = 275;
        var body = (StackPanel)((ScrollViewer)dialog.Content!).Content!;
        var status = Label(linux
            ? $"Доступна версия {release.Version}. Для установки система спросит пароль администратора, VPN переподключится."
            : $"Доступна версия {release.Version}. Для установки Windows запросит права администратора.", 15, TextColor);
        using var download = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        dialog.Closed += (_, _) => download.Cancel();
        var install = new Button { Content = "Скачать обновление", HorizontalAlignment = HorizontalAlignment.Stretch };
        install.Click += async (_, _) =>
        {
            install.IsEnabled = false;
            status.Text = "Скачиваю обновление…";
            try
            {
                var progress = new Progress<int>(percent => status.Text = $"Загружено {percent} %");
                if (linux)
                {
                    var script = await linuxUpdater.DownloadAsync(release, progress, download.Token);
                    status.Text = "Устанавливаю… Введи пароль администратора в системном окне.";
                    await linuxUpdater.InstallAsync(script, download.Token);
                    dialog.Close();
                    LinuxUpdater.RelaunchAfterExit();
                    await ShutdownAsync();
                    (Application.Current?.ApplicationLifetime as
                        Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Shutdown();
                    return;
                }
                await updater.DownloadAndLaunchAsync(release, progress, download.Token);
                dialog.Close();
            }
            catch (Exception problem) when (problem is HttpRequestException or IOException or OperationCanceledException or
                UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidDataException)
            {
                if (download.IsCancellationRequested) return;
                FailureLog.Write(FailureStage.UpdateInstall, problem);
                status.Text = problem switch
                {
                    InvalidDataException => "Проверка целостности не пройдена. Установка отменена.",
                    OperationCanceledException when linux => "Установка отменена: пароль администратора не введён.",
                    OperationCanceledException => "Сервер обновлений не ответил вовремя. Повтори загрузку.",
                    FileNotFoundException => "Не найден pkexec. Обнови вручную: скачай L0reVPN-Linux-x64.tar.gz и запусти sudo ./install.sh $USER.",
                    HttpRequestException e when e.StatusCode != null => $"Сервер обновлений вернул HTTP {(int)e.StatusCode}.",
                    HttpRequestException => "Не удалось подключиться к серверу обновлений.",
                    IOException when linux => $"Установка не удалась: {problem.Message}",
                    UnauthorizedAccessException => "Система запретила запись в папку обновлений.",
                    System.ComponentModel.Win32Exception e => $"Windows не запустила установщик. Код {e.NativeErrorCode}.",
                    _ => $"Не удалось получить или сохранить обновление. Код 0x{problem.HResult:X8}."
                };
                install.IsEnabled = true;
            }
        };
        var later = new Button { Content = "Позже", HorizontalAlignment = HorizontalAlignment.Stretch };
        later.Click += (_, _) =>
        {
            postponedUpdate = release.Version;
            dialog.Close();
        };
        body.Children.Add(status);
        body.Children.Add(install);
        body.Children.Add(later);
        await dialog.ShowDialog(this);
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
        subscriptionTrack = null;
        settingsButton.IsEnabled = view.Account is not null;
        var settingsLabel = screen == "settings" ? "К подключению" : "Настройки";
        AutomationProperties.SetName(settingsButton, settingsLabel);
        ToolTip.SetTip(settingsButton, settingsLabel);
        body.Content = view.Account is null ? DrawAuth() : screen switch
        {
            "settings" => DrawSettings(),
            "author" => DrawAuthor(),
            _ => DrawHome(offset),
        };
        TrayMenuChanged?.Invoke();
    }

    private Control TopBar()
    {
        var bar = new Grid { ColumnDefinitions = new("*,Auto"), Background = Brush.Parse("#1A1624") };
        var drag = new Border { Background = Brushes.Transparent, Padding = new Thickness(12, 0) };
        var mark = new Border
        {
            Width = 26, Height = 26, CornerRadius = new CornerRadius(8), Background = Lavender,
            Child = Glyph(ShieldPath, ActiveInk, 15),
        };
        var brand = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 9, VerticalAlignment = VerticalAlignment.Center,
            Children = { mark, Tech("L0reVPN", 16, TextColor, true) },
        };
        drag.Child = brand;
        drag.PointerPressed += (_, args) =>
        {
            if (args.GetCurrentPoint(drag).Properties.IsLeftButtonPressed) BeginMoveDrag(args);
        };
        bar.Children.Add(drag);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 9, 0),
        };
        var minimize = HeaderButton(MinimizePath, "Свернуть", () =>
        {
            WindowState = WindowState.Minimized;
            return Task.CompletedTask;
        });
        actions.Children.Add(settingsButton);
        actions.Children.Add(minimize);
        actions.Children.Add(HeaderButton(ClosePath, "Скрыть в трей", HideToTrayAsync));
        Grid.SetColumn(actions, 1);
        bar.Children.Add(actions);
        return new Border { BorderBrush = PanelStroke, BorderThickness = new Thickness(0, 0, 0, 1), Child = bar };
    }

    private Control DrawAuth()
    {
        var fields = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        fields.Children.Add(Label("Вход в L0reVPN", 22, TextColor, true));
        if (view.Message is { } message) fields.Children.Add(Feedback(message));
        if (string.IsNullOrWhiteSpace(Settings.ConfiguredOrigin))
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
        fields.Children.Add(submit);

        var welcome = new Grid { RowDefinitions = new("*,Auto"), RowSpacing = 9 };
        var spot = Portrait(216, 240);
        spot.HorizontalAlignment = HorizontalAlignment.Center;
        spot.VerticalAlignment = VerticalAlignment.Center;
        welcome.Children.Add(spot);
        var caption = Label("Войди с логином и паролем, которые выдал администратор.", 12, Muted);
        Grid.SetRow(caption, 1);
        welcome.Children.Add(caption);
        return Pair(Card(welcome, 16), Card(fields, 19));
    }

    private Control DrawHome(double oldOffset)
    {
        var nodes = view.Nodes ?? [];
        if (selected is null || !nodes.Any(node => node.Id == selected))
            selected = nodes.FirstOrDefault(node => node.Status == "online")?.Id;
        var choice = nodes.FirstOrDefault(node => node.Id == selected);
        return Pair(ConnectionCard(choice), ServerCatalog(nodes, oldOffset));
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
        var statusColor = view.Stage == VpnStage.Connected ? Mint :
            view.Stage is VpnStage.Error or VpnStage.ServerUnavailable ? Warning : TextColor;
        var content = new Grid { RowDefinitions = new("*,Auto,Auto"), RowSpacing = 9 };
        var connection = new Grid();
        var portrait = Portrait(189, 199);
        portrait.HorizontalAlignment = HorizontalAlignment.Right;
        portrait.VerticalAlignment = VerticalAlignment.Center;
        connection.Children.Add(portrait);
        var summary = new StackPanel
        {
            Spacing = 10, Width = 187, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        summary.Children.Add(StateChip(active ? "VIP АКТИВЕН" : "Подписка VIP", active ? Mint : Warning));
        var title = Tech(heading, 20, statusColor, true);
        title.LineHeight = 24;
        summary.Children.Add(title);
        if (choice is not null)
        {
            var name = Label(choice.Name, 12, Muted, true);
            name.TextWrapping = TextWrapping.NoWrap;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            summary.Children.Add(name);
        }
        else if (subscription is { Active: false })
            summary.Children.Add(Label("VIP выдаёт администратор сервиса.", 12, Muted));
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
            var powerLabel = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { Glyph(PowerPath, ActiveInk, 15), Label(action, 13, ActiveInk, true) },
            };
            var power = Button(powerLabel, ToggleConnectionAsync, true);
            AutomationProperties.SetName(power, action);
            power.IsEnabled = CanToggle;
            footer.Children.Add(power);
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
        var card = Card(content, 14);
        card.Background = new LinearGradientBrush
        {
            StartPoint = RelativePoint.TopLeft, EndPoint = RelativePoint.BottomRight,
            GradientStops = { new GradientStop(Color.Parse("#2C223F"), 0), new GradientStop(Color.Parse("#1B1628"), 1) },
        };
        card.BorderBrush = Brush.Parse("#453855");
        return card;
    }

    private Control SubscriptionWidget()
    {
        remainingText = Tech("", 11.5, Lavender, true);
        expiryText = Tech("", 9.5, Muted);
        expiryText.VerticalAlignment = VerticalAlignment.Center;
        subscriptionTrack = new Grid { ClipToBounds = true };
        subscriptionFill = new Border { CornerRadius = new CornerRadius(3) };
        subscriptionTrack.Children.Add(subscriptionFill);
        var bar = new Border
        {
            Height = 5, CornerRadius = new CornerRadius(3), Background = Brush.Parse("#433753"),
            Child = subscriptionTrack, ClipToBounds = true,
        };
        UpdateSubscription();
        var figures = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 5 };
        figures.Children.Add(remainingText);
        Grid.SetColumn(expiryText, 1);
        figures.Children.Add(expiryText);
        return new Border
        {
            Padding = new Thickness(9, 7), CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1), BorderBrush = PanelStroke, Background = MeterSurface,
            Child = new StackPanel { Spacing = 6, Children = { figures, bar } },
        };
    }

    private void UpdateSubscription()
    {
        if (subscriptionTrack is null || remainingText is null || expiryText is null || subscriptionFill is null ||
            view.Subscription?.ExpiresAt is not { } expiry) return;
        var data = SubscriptionCountdown.Calculate(DateTimeOffset.Now, view.Subscription.StartsAt, expiry);
        var color = data.Warning ? Warning : Lavender;
        remainingText.Text = data.Remaining;
        remainingText.Foreground = color;
        expiryText.Text = $"До {expiry.ToLocalTime():dd.MM.yyyy · HH:mm}";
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
        var header = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 6 };
        var title = Label("Серверы", 17, TextColor, true);
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);
        var refresh = HeaderButton(RefreshPath, "Обновить серверы", () => DoAsync(() => controller.RefreshAsync(lifetime.Token)));
        refresh.IsEnabled = !busy;
        Grid.SetColumn(refresh, 1);
        header.Children.Add(refresh);
        panel.Children.Add(header);
        if (nodes.Count == 0)
        {
            var empty = Label(view.Subscription?.Active == true ? "Нет доступных серверов" : "Серверы доступны с VIP", 13, Muted);
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            empty.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(empty, 1);
            panel.Children.Add(empty);
        }
        else
        {
            var list = new StackPanel { Spacing = 6 };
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
        var row = new Grid { ColumnDefinitions = new("28,*,Auto"), ColumnSpacing = 7 };
        row.Children.Add(new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(7), Background = Brush.Parse("#352A47"),
            Child = Glyph(GlobePath, Lavender, 15),
        });
        var name = Label(node.Name, 12.5, TextColor, true);
        name.TextWrapping = TextWrapping.NoWrap;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var caption = Tech($"{node.City}, {node.Country}  ·  {(node.Protocol == "amneziawg" ? "AmneziaWG" : "WireGuard")}", 9.5, Muted);
        caption.TextWrapping = TextWrapping.NoWrap;
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        var details = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children = { name, caption } };
        Grid.SetColumn(details, 1);
        row.Children.Add(details);

        var ping = node.PingMs is { } ms ? $"Пинг {ms} мс" : "Пинг —";
        var stats = new StackPanel
        {
            Spacing = 3, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
        };
        if (online)
        {
            var latency = Tech(ping, 9.5, isSelected ? Mint : Lavender, true);
            latency.TextAlignment = TextAlignment.Right;
            stats.Children.Add(new Border
            {
                Background = isSelected ? Brush.Parse("#34384C") : MeterSurface,
                Padding = new Thickness(4, 2), CornerRadius = new CornerRadius(4), Child = latency,
                HorizontalAlignment = HorizontalAlignment.Right,
            });
            var users = Tech(node.ConnectedUsers is { } count ? $"{count} онлайн" : "— онлайн", 9.5, Muted);
            users.TextAlignment = TextAlignment.Right;
            stats.Children.Add(users);
        }
        else stats.Children.Add(Tech("Недоступен", 9.5, Warning));
        Grid.SetColumn(stats, 2);
        row.Children.Add(stats);

        if (!online)
            return new Border
            {
                Padding = new Thickness(8, 7), CornerRadius = new CornerRadius(9), Background = PanelColor,
                BorderThickness = new Thickness(1), BorderBrush = PanelStroke, Child = row,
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
        item.MinHeight = 50;
        item.Padding = new Thickness(8, 6);
        item.CornerRadius = new CornerRadius(9);
        item.Background = Brush.Parse(isSelected ? "#35294A" : "#221C30");
        item.BorderBrush = isSelected ? ActiveBorder : PanelStroke;
        AutomationProperties.SetName(item, node.Name);
        return item;
    }

    private static Grid Pair(Control main, Control aside)
    {
        var grid = new Grid { ColumnDefinitions = new("55*,45*"), ColumnSpacing = 10 };
        grid.Children.Add(main);
        Grid.SetColumn(aside, 1);
        grid.Children.Add(aside);
        return grid;
    }

    private static Grid Portrait(double width, double height)
    {
        var art = new Grid { Width = width, Height = height, IsHitTestVisible = false };
        art.Children.Add(new Ellipse
        {
            Width = width - 18, Height = width - 18, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Stroke = Brush.Parse("#625179"), StrokeThickness = 1,
            Fill = new RadialGradientBrush
            {
                GradientStops = { new GradientStop(Color.Parse("#46365C"), 0), new GradientStop(Color.Parse("#2E2340"), 1) },
            },
        });
        art.Children.Add(new Image
        {
            Name = "TaiMascot", Source = Tai.Value, Stretch = Stretch.Uniform,
            Width = width, Height = height, VerticalAlignment = VerticalAlignment.Center,
        });
        return art;
    }

    private static Border StateChip(string caption, IBrush color) => new()
    {
        Background = Brush.Parse("#372C49"), Padding = new Thickness(7, 4), CornerRadius = new CornerRadius(5),
        HorizontalAlignment = HorizontalAlignment.Left, Child = Tech(caption, 10, color, true),
    };

    private static Border Feedback(string message) => new()
    {
        Background = Brush.Parse("#392632"), BorderBrush = Brush.Parse("#614050"), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(7), Padding = new Thickness(8, 5), Child = Label(message, 11, ErrorColor),
    };

    private const string ShieldPath = "M12 2 3 6v5c0 5.55 3.84 10.74 9 12 5.16-1.26 9-6.45 9-12V6l-9-4Zm-1.25 14.5-4-4 1.4-1.4 2.6 2.6 5-5 1.4 1.4-6.4 6.4Z";
    private const string RefreshPath = "M17.65 6.35A7.95 7.95 0 1 0 12 20v-2a6 6 0 1 1 4.22-10.27L13 11h7V4l-2.35 2.35Z";
    private const string GlobePath = "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20Zm6.92 6h-3a15.7 15.7 0 0 0-1.38-3.56A8 8 0 0 1 18.92 8ZM12 4c.83 1.2 1.48 2.55 1.9 4h-3.8A14 14 0 0 1 12 4ZM4.26 14a8 8 0 0 1 0-4h3.38a17 17 0 0 0 0 4H4.26Zm.82 2h3c.34 1.24.8 2.43 1.38 3.56A8 8 0 0 1 5.08 16Zm3-8h-3a8 8 0 0 1 4.38-3.56A15.7 15.7 0 0 0 8.08 8ZM12 20a14 14 0 0 1-1.9-4h3.8a14 14 0 0 1-1.9 4Zm2.36-6H9.64a15.2 15.2 0 0 1 0-4h4.72a15.2 15.2 0 0 1 0 4ZM16.36 14a17 17 0 0 0 0-4h3.38a8 8 0 0 1 0 4Zm2.56 2a8 8 0 0 1-4.38 3.56A15.7 15.7 0 0 0 15.92 16h3Z";
    private const string GearPath = "M10 2h4l.6 2.4 1.5.8 2.4-.7 2 3.5-1.7 1.8v1.7l1.7 1.8-2 3.5-2.4-.7-1.5.8-.6 2.4h-4l-.6-2.4-1.5-.8-2.4.7-2-3.5 1.7-1.8V9.8L3.5 8l2-3.5 2.4.7 1.5-.8L10 2Zm2 5.8a2.9 2.9 0 1 0 0 5.8 2.9 2.9 0 0 0 0-5.8Z";
    private const string MinimizePath = "M4 11h16v2H4Z";
    private const string ClosePath = "m6 4.6 6 6 6-6 1.4 1.4-6 6 6 6-1.4 1.4-6-6-6 6L4.6 18l6-6-6-6Z";
    private const string PowerPath = "M11 2h2v10h-2V2ZM7 4.2l1.2 1.6a7 7 0 1 0 7.6 0L17 4.2a9 9 0 1 1-10 0Z";

    private static PathIcon Glyph(string path, IBrush color, double size) => new()
    {
        Data = Geometry.Parse(path), Foreground = color, Width = size, Height = size,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    private Button HeaderButton(string path, string name, Func<Task> click)
    {
        var button = Button(Glyph(path, Lavender, 14), click);
        button.Width = 29;
        button.Height = 27;
        button.MinHeight = 0;
        button.Padding = new Thickness(0);
        button.CornerRadius = new CornerRadius(7);
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        return button;
    }

    private Control DrawSettings()
    {
        var preferences = new StackPanel { Spacing = 8 };
        var actions = new StackPanel { Spacing = 8 };
        actions.Children.Add(Label("Аккаунт", 20, TextColor, true));
        preferences.Children.Add(Label("Настройки", 20, TextColor, true));
        actions.Children.Add(Tech(view.Account!.Login, 13, Muted));
        if (OperatingSystem.IsWindows())
        {
            var auto = new CheckBox { Content = "Запускать при входе в Windows", IsChecked = Settings.AutoStartEnabled() };
            auto.IsCheckedChanged += (_, _) => { if (OperatingSystem.IsWindows()) Settings.AutoStart(auto.IsChecked == true); };
            preferences.Children.Add(auto);
        }
        else
        {
            var auto = new CheckBox { Content = "Запускать при входе", IsChecked = Settings.LinuxAutoStartEnabled };
            auto.IsCheckedChanged += (_, _) => Settings.LinuxAutoStart(auto.IsChecked == true);
            preferences.Children.Add(auto);
        }
        resume = File.Exists(Path.Combine(Settings.Data, "resume"));
        var restore = new CheckBox { Content = "Восстанавливать подключение при запуске", IsChecked = resume };
        restore.IsCheckedChanged += (_, _) =>
        {
            Directory.CreateDirectory(Settings.Data);
            resume = restore.IsChecked == true;
            if (resume) File.WriteAllText(Path.Combine(Settings.Data, "resume"), "");
            else File.Delete(Path.Combine(Settings.Data, "resume"));
            SavePreferred(view.ConnectedServer);
        };
        preferences.Children.Add(restore);
        if (OperatingSystem.IsWindows())
            preferences.Children.Add(Button("Журнал сбоев", OpenFailureLog));
        actions.Children.Add(Button("Устройства", () => DoAsync(async () =>
        {
            var devices = await controller.DevicesAsync(lifetime.Token);
            await DeviceDialog(devices);
        })));
        actions.Children.Add(Button("Помощь и данные", () => MessageDialog("О сервисе",
            "Для помощи обратитесь к администратору сервиса. Соблюдайте применимое законодательство. " +
            "Мы храним данные аккаунта, устройства и события подключения для работы VPN. Содержимое трафика не сохраняется.")));
        actions.Children.Add(Button("От автора", () =>
        {
            screen = "author";
            Draw();
            return Task.CompletedTask;
        }));
        actions.Children.Add(Button("Выйти из аккаунта", () => DoAsync(async () =>
        {
            SavePreferred(null);
            await controller.LogoutAsync(lifetime.Token);
        })));
        return Pair(Card(preferences, 15), Card(actions, 15));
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
        var note = new StackPanel { Spacing = 12 };
        var header = new DockPanel();
        var back = Button("← Настройки", () =>
        {
            screen = "settings";
            Draw();
            return Task.CompletedTask;
        });
        DockPanel.SetDock(back, Dock.Right);
        header.Children.Add(back);
        header.Children.Add(Label("От автора", 20, TextColor, true));
        note.Children.Add(header);
        using var stream = typeof(MainWindow).Assembly.GetManifestResourceStream("L0reVPN.Author.txt")!;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
            if (!string.IsNullOrWhiteSpace(line)) note.Children.Add(Label(line, 15, TextColor));
        note.Children.Add(Label("— Emptyroom", 14, Lavender, true));
        return Card(new ScrollViewer { Content = note }, 16);
    }

    private async Task DeviceDialog(ClientDevice[] devices)
    {
        var dialog = Dialog("Устройства");
        var body = (StackPanel)((ScrollViewer)dialog.Content!).Content!;
        foreach (var device in devices)
        {
            var text = device.DeviceName + (device.RevokedAt.HasValue ? " · отозвано" : "");
            body.Children.Add(Label(text, 14, TextColor));
            if (!device.RevokedAt.HasValue)
                body.Children.Add(Button("Отозвать " + device.DeviceName, async () =>
                {
                    await controller.RevokeAsync(device.Id, lifetime.Token);
                    dialog.Close();
                }));
        }
        if (devices.Length == 0) body.Children.Add(Label("Устройств пока нет.", 14, Muted));
        body.Children.Add(Button("Закрыть", () => { dialog.Close(); return Task.CompletedTask; }));
        await dialog.ShowDialog(this);
    }

    private Task MessageDialog(string title, string message)
    {
        var dialog = Dialog(title);
        var body = (StackPanel)((ScrollViewer)dialog.Content!).Content!;
        body.Children.Add(Label(message, 15, TextColor));
        body.Children.Add(Button("Закрыть", () => { dialog.Close(); return Task.CompletedTask; }));
        return dialog.ShowDialog(this);
    }

    private static Window Dialog(string title) => new()
    {
        Title = title, Width = 430, Height = 410, Background = BackgroundColor,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        Content = new ScrollViewer { Content = new StackPanel { Margin = new Thickness(18), Spacing = 10 } },
    };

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
            Content = content, IsEnabled = !busy, CornerRadius = new CornerRadius(11),
            Padding = new Thickness(10, 5), MinHeight = 33, BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
            Background = Brush.Parse("#272034"), BorderBrush = PanelStroke, Foreground = TextColor,
        };
        button.Resources["ButtonBackgroundPointerOver"] = HoverSurface;
        button.Resources["ButtonBorderBrushPointerOver"] = ActiveBorder;
        button.Resources["ButtonForegroundPointerOver"] = button.Foreground;
        if (primary)
        {
            button.Background = Brush.Parse("#BCE6CE");
            button.BorderBrush = Brush.Parse("#D4F1DD");
            button.Foreground = ActiveInk;
            button.FontWeight = FontWeight.SemiBold;
            button.MinHeight = 39;
            var hover = Brush.Parse("#D0F4E0");
            button.Resources["ButtonBackgroundPointerOver"] = hover;
            button.Resources["ButtonBorderBrushPointerOver"] = hover;
            button.Resources["ButtonForegroundPointerOver"] = button.Foreground;
            button.Resources["ButtonBackgroundPressed"] = Brush.Parse("#A1DAB9");
            button.Resources["ButtonForegroundPressed"] = button.Foreground;
        }
        button.Click += async (_, _) => await click();
        return button;
    }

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
        input.MinHeight = 33;
        input.Padding = new Thickness(9, 5);
        input.Background = Brush.Parse("#15111F");
        input.BorderBrush = PanelStroke;
        input.Foreground = TextColor;
        input.CornerRadius = new CornerRadius(9);
        return new StackPanel
        {
            Spacing = 3, Children = { Label(title, 12, TextColor, true), input },
        };
    }

    private static Border Card(Control content, double padding = 22) => new()
    {
        Child = content, Background = PanelColor, BorderBrush = PanelStroke, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(13), Padding = new Thickness(padding),
    };
}
