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
    private static readonly Lazy<Bitmap> NightScene = new(() =>
    {
        using var stream = typeof(MainWindow).Assembly.GetManifestResourceStream("L0reVPN.NightScene.webp")
            ?? throw new InvalidOperationException("The connection artwork is missing.");
        return new Bitmap(stream);
    });

    private readonly VpnController controller;
    private readonly WindowNotificationManager notices;
    private VpnStage lastNotice;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(25) };
    private readonly StackPanel root = new() { Spacing = 20, Margin = new Thickness(24, 20, 24, 30), MaxWidth = 1100 };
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
        Width = 1000;
        Height = 700;
        MinWidth = 390;
        MinHeight = 550;
        Background = BackgroundColor;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Content = new ScrollViewer { Content = root };
        notices = new WindowNotificationManager(this) { MaxItems = 2 };
        Closing += async (_, args) =>
        {
            if (allowClose) return;
            args.Cancel = true;
            if (OperatingSystem.IsWindows()) Hide();
            else { await ShutdownAsync(); Close(); }
        };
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

    public async Task ShutdownAsync()
    {
        timer.Stop();
        if (view.ConnectedServer is not null) await controller.DisconnectAsync(lifetime.Token);
        lifetime.Cancel();
        allowClose = true;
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
        root.Children.Clear();
        root.Children.Add(TopBar());
        if (view.Account is null)
        {
            DrawAuth();
            return;
        }
        if (view.Message is { } message)
            root.Children.Add(Feedback(message));
        if (screen == "settings") DrawSettings();
        else DrawHome();
    }

    private Control TopBar()
    {
        var bar = new Grid { ColumnDefinitions = new("*,Auto"), Margin = new Thickness(0, 0, 0, 4) };
        var mark = new Border
        {
            Width = 38, Height = 38, CornerRadius = new CornerRadius(11), Background = Lavender,
            Child = Glyph(ShieldPath, BackgroundColor, 20),
        };
        var brand = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 11, VerticalAlignment = VerticalAlignment.Center };
        brand.Children.Add(mark);
        var name = Label("L0reVPN", 24, TextColor, true);
        name.VerticalAlignment = VerticalAlignment.Center;
        brand.Children.Add(name);
        bar.Children.Add(brand);
        if (view.Account is null) return bar;

        var settings = Button(screen == "home" ? "Настройки" : "К подключению", () =>
        {
            screen = screen == "home" ? "settings" : "home";
            Draw();
            return Task.CompletedTask;
        });
        Grid.SetColumn(settings, 1);
        bar.Children.Add(settings);
        return bar;
    }

    private void DrawAuth()
    {
        var title = Label("Вход в L0reVPN", 31, TextColor, true);
        var fields = new StackPanel { Spacing = 16, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 390 };
        fields.Children.Add(title);
        fields.Children.Add(Label("Введи логин и пароль, которые выдал администратор.", 14, Muted));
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
        var form = Card(fields, 30);
        var scene = Scene(new Grid(), isSignIn: true);
        root.Children.Add(AdaptivePair(scene, form, "1.06*,1*"));
    }

    private void DrawHome()
    {
        var nodes = view.Nodes ?? [];
        if (selected is null || !nodes.Any(node => node.Id == selected))
            selected = nodes.FirstOrDefault(node => node.Status == "online")?.Id;
        var choice = nodes.FirstOrDefault(node => node.Id == selected);
        var active = view.Stage == VpnStage.Connected;
        var inProgress = view.Stage is VpnStage.Connecting or VpnStage.Disconnecting or VpnStage.Reconnecting;
        root.Children.Add(AdaptivePair(ConnectionCard(choice, active, inProgress), ServerCatalog(nodes, inProgress), "1.08*,1*"));
    }

    private Control ConnectionCard(VpnNode? choice, bool active, bool inProgress)
    {
        var subscription = view.Subscription;
        var heading = view.Stage switch
        {
            VpnStage.Connected => "VPN подключён",
            VpnStage.Connecting => "Подключаемся…",
            VpnStage.Disconnecting => "Отключаемся…",
            VpnStage.Reconnecting => "Переподключение…",
            VpnStage.ServerUnavailable => "Сервер недоступен",
            VpnStage.Error => "Ошибка подключения",
            _ => subscription?.Status switch
            {
                "pending" => "Ожидает\nактивации",
                "expired" => "Срок VIP истёк",
                "suspended" => "VIP приостановлен",
                "cancelled" => "Подписка отменена",
                "active" => "VPN отключён",
                _ => "Загружаем доступ…",
            },
        };
        var state = subscription?.Active == true ? "VIP активен" : "Подписка VIP";
        var title = Label(heading, 38, TextColor, true);
        title.LineHeight = 44;
        var summary = new StackPanel { Spacing = 15, MaxWidth = 276, HorizontalAlignment = HorizontalAlignment.Left };
        summary.Children.Add(StateChip(state, subscription?.Active == true ? Mint : Warning));
        summary.Children.Add(title);
        if (choice is not null && active)
            summary.Children.Add(Label($"{choice.Name} · с {view.ConnectedAt?.ToLocalTime():HH:mm}", 15, TextColor));
        else if (choice is not null && subscription?.Active == true)
            summary.Children.Add(Label($"Выбран сервер {choice.Name}", 15, TextColor));
        else if (subscription is { Active: false })
            summary.Children.Add(Label("Для доступа обратись к администратору сервиса.", 15, TextColor));
        if (subscription is { Active: true, ExpiresAt: { } expires })
            summary.Children.Add(Label($"Доступ до {expires.LocalDateTime:dd.MM.yyyy}", 13, Muted));

        var content = new Grid { RowDefinitions = new("Auto,*,Auto"), Margin = new Thickness(26) };
        content.Children.Add(summary);
        Button? action = null;
        if (active || subscription?.Active == true)
        {
            var power = Button(active ? "Отключиться" : "Подключиться", () => DoAsync(async () =>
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
            }), true);
            power.MinWidth = 180;
            power.HorizontalAlignment = HorizontalAlignment.Left;
            power.IsEnabled = !busy && !inProgress && (active || choice?.Status == "online");
            Grid.SetRow(power, 2);
            content.Children.Add(power);
            action = power;
        }
        else if (view.Account is { } account && subscription is not null)
        {
            var copy = Button("Скопировать логин", async () =>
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
            });
            copy.HorizontalAlignment = HorizontalAlignment.Left;
            Grid.SetRow(copy, 2);
            content.Children.Add(copy);
            action = copy;
        }
        var card = Scene(content);
        card.SizeChanged += (_, evt) =>
        {
            var compact = evt.NewSize.Width < 410;
            title.FontSize = compact ? 30 : 38;
            title.LineHeight = compact ? 36 : 44;
            summary.MaxWidth = Math.Clamp(evt.NewSize.Width * (compact ? .47 : .49), 148, 276);
            if (action is not null)
                action.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        };
        return card;
    }

    private Control ServerCatalog(IReadOnlyList<VpnNode> nodes, bool inProgress)
    {
        var panel = new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 18 };
        var header = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 12 };
        var info = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(Label("Серверы", 22, TextColor, true));
        if (nodes.Count > 0) info.Children.Add(StateChip(nodes.Count.ToString(), Lavender));
        header.Children.Add(info);
        var refresh = Button(Glyph(RefreshPath, Lavender, 19), () => DoAsync(() => controller.RefreshAsync(lifetime.Token)));
        refresh.Width = 40;
        refresh.Height = 40;
        refresh.Padding = default;
        AutomationProperties.SetName(refresh, "Обновить серверы");
        ToolTip.SetTip(refresh, "Обновить серверы");
        Grid.SetColumn(refresh, 1);
        header.Children.Add(refresh);
        panel.Children.Add(header);

        var list = new StackPanel { Spacing = 9 };
        if (nodes.Count == 0)
        {
            var empty = new StackPanel { Spacing = 9, MaxWidth = 320, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            var badge = new Border
            {
                Width = 58, Height = 58, CornerRadius = new CornerRadius(18), Background = Brush.Parse("#302645"),
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 7),
                Child = Glyph(GlobePath, Lavender, 27),
            };
            empty.Children.Add(badge);
            var active = view.Subscription?.Active == true;
            var title = Label(active ? "Нет доступных серверов" : "Список пока закрыт", 19, TextColor, true);
            title.TextAlignment = TextAlignment.Center;
            empty.Children.Add(title);
            var message = Label(active ? "Новые серверы появятся здесь автоматически." : "Серверы появятся после активации VIP.", 14, Muted);
            message.TextAlignment = TextAlignment.Center;
            empty.Children.Add(message);
            Grid.SetRow(empty, 1);
            panel.Children.Add(empty);
        }
        else
        {
            foreach (var node in nodes) list.Children.Add(ServerRow(node, inProgress));
            Grid.SetRow(list, 1);
            panel.Children.Add(list);
        }
        return Card(panel, 22);
    }

    private Control ServerRow(VpnNode node, bool inProgress)
    {
        var isSelected = selected == node.Id;
        var online = node.Status == "online";
        var row = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 12 };
        var marker = new Border
        {
            Width = 42, Height = 42, CornerRadius = new CornerRadius(12), Background = Brush.Parse("#322844"),
            VerticalAlignment = VerticalAlignment.Center, Child = Glyph(GlobePath, Lavender, 20),
        };
        row.Children.Add(marker);
        var details = new StackPanel { Spacing = 4 };
        details.Children.Add(Label(node.Name, 15, TextColor, true));
        var ping = online ? $" · Пинг {node.PingMs?.ToString() ?? "—"}" + (node.PingMs.HasValue ? " мс" : "") : "";
        var protocol = node.Protocol == "amneziawg" ? "AmneziaWG" : "WireGuard";
        details.Children.Add(Label($"{node.City}, {node.Country} · {protocol}{ping}", 12, Muted));
        if (online)
        {
            var rate = node.ConnectedUsers == 0 ? 0 : node.VpnTrafficBps;
            var traffic = rate switch
            {
                null => "—",
                0 => "0 Мбит/с",
                < 1_000 => $"{rate} бит/с",
                < 1_000_000 => $"{rate / 1_000d:0.#} Кбит/с",
                _ => $"{rate / 1_000_000d:0.##} Мбит/с"
            };
            var users = node.ConnectedUsers?.ToString() ?? "—";
            details.Children.Add(Label($"Трафик VPN {traffic} · Пользователи {users}", 12, Muted));
        }
        else details.Children.Add(Label("Недоступен", 12, Warning));
        Grid.SetColumn(details, 1);
        row.Children.Add(details);
        if (isSelected)
        {
            var check = Glyph(CheckPath, Mint, 16);
            Grid.SetColumn(check, 2);
            row.Children.Add(check);
        }
        if (!online)
            return new Border
            {
                Padding = new Thickness(12), CornerRadius = new CornerRadius(14), Background = Brush.Parse("#221D30"),
                BorderThickness = new Thickness(1), BorderBrush = PanelStroke, Child = row,
            };
        var item = Button(row, async () =>
        {
            if (selected == node.Id) return;
            selected = node.Id;
            if (view.Stage != VpnStage.Connected) Draw();
            else await DoAsync(async () =>
            {
                await controller.ConnectAsync(node.Id, lifetime.Token);
                if (controller.Current.Stage == VpnStage.Connected) SavePreferred(node.Id);
            });
        });
        item.IsEnabled = !busy && !inProgress;
        item.HorizontalAlignment = HorizontalAlignment.Stretch;
        item.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        item.Padding = new Thickness(12);
        item.CornerRadius = new CornerRadius(14);
        item.Background = Brush.Parse(isSelected ? "#322646" : "#241E33");
        item.BorderBrush = isSelected ? Brush.Parse("#785CA3") : PanelStroke;
        AutomationProperties.SetName(item, node.Name);
        return item;
    }

    private Grid AdaptivePair(Control main, Control aside, string columns)
    {
        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 16 };
        grid.Children.Add(main);
        grid.Children.Add(aside);
        bool? wide = null;
        void Layout(double width)
        {
            var split = width >= 802;
            if (split == wide) return;
            wide = split;
            grid.ColumnDefinitions = new ColumnDefinitions(split ? columns : "*");
            grid.RowDefinitions = new RowDefinitions(split ? "Auto" : "Auto,Auto");
            Grid.SetColumn(aside, split ? 1 : 0);
            Grid.SetRow(aside, split ? 0 : 1);
        }
        Layout((ClientSize.Width > 0 ? ClientSize.Width : Width) - root.Margin.Left - root.Margin.Right);
        grid.SizeChanged += (_, evt) => Layout(evt.NewSize.Width);
        return grid;
    }

    private static Control Scene(Control content, bool isSignIn = false)
    {
        var corner = new CornerRadius(24);
        var backdrop = new Border
        {
            CornerRadius = corner,
            Background = new ImageBrush(NightScene.Value) { Stretch = Stretch.UniformToFill },
        };
        var shading = new Border
        {
            CornerRadius = corner,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(240, 33, 25, 50), 0),
                    new GradientStop(Color.FromArgb(170, 35, 25, 54), .53),
                    new GradientStop(Color.FromArgb(12, 31, 24, 48), 1),
                },
            },
        };
        var portrait = new Image
        {
            Name = "TaiMascot", Source = Tai.Value, Width = 320, Height = 320, Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 8, 8, 0), VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = isSignIn ? HorizontalAlignment.Center : HorizontalAlignment.Right,
            IsHitTestVisible = false,
        };
        var visual = new Grid { Children = { backdrop, shading, portrait, content } };
        var card = new Border
        {
            MinHeight = isSignIn ? 448 : 424, CornerRadius = corner, BorderBrush = Brush.Parse("#493762"),
            BorderThickness = new Thickness(1), Background = PanelColor, Child = visual,
        };
        card.SizeChanged += (_, evt) =>
        {
            var compact = evt.NewSize.Width < 410;
            var size = isSignIn
                ? Math.Clamp(evt.NewSize.Width * .86, 200, compact ? 224 : 400)
                : Math.Clamp(evt.NewSize.Width * .55, 188, compact ? 205 : 302);
            portrait.Width = portrait.Height = size;
            if (!isSignIn) portrait.Margin = new Thickness(0, 8, 6, compact ? 81 : 0);
            card.MinHeight = isSignIn ? (compact ? 218 : 448) : (compact ? 362 : 424);
        };
        return card;
    }

    private static Border StateChip(string caption, IBrush color)
    {
        var label = Label(caption, 12, color, true);
        label.VerticalAlignment = VerticalAlignment.Center;
        return new Border
        {
            Background = Brush.Parse("#332844"), Padding = new Thickness(9, 5), CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Child = label,
        };
    }

    private static Border Feedback(string message) => new()
    {
        Background = Brush.Parse("#392632"), BorderBrush = Brush.Parse("#614050"), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10), Padding = new Thickness(13, 10), Child = Label(message, 13, ErrorColor),
    };

    private const string ShieldPath = "M12 2 3 6v5c0 5.55 3.84 10.74 9 12 5.16-1.26 9-6.45 9-12V6l-9-4Zm-1.25 14.5-4-4 1.4-1.4 2.6 2.6 5-5 1.4 1.4-6.4 6.4Z";
    private const string RefreshPath = "M17.65 6.35A7.95 7.95 0 0 0 12 4a8 8 0 1 0 7.93 9h-2.02A6 6 0 1 1 12 6c1.66 0 3.14.69 4.22 1.78L13 11h7V4l-2.35 2.35Z";
    private const string GlobePath = "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20Zm6.92 6h-3a15.7 15.7 0 0 0-1.38-3.56A8 8 0 0 1 18.92 8ZM12 4c.83 1.2 1.48 2.55 1.9 4h-3.8A14 14 0 0 1 12 4ZM4.26 14a8 8 0 0 1 0-4h3.38a17 17 0 0 0 0 4H4.26Zm.82 2h3c.34 1.24.8 2.43 1.38 3.56A8 8 0 0 1 5.08 16Zm3-8h-3a8 8 0 0 1 4.38-3.56A15.7 15.7 0 0 0 8.08 8ZM12 20a14 14 0 0 1-1.9-4h3.8a14 14 0 0 1-1.9 4Zm2.36-6H9.64a15.2 15.2 0 0 1 0-4h4.72a15.2 15.2 0 0 1 0 4Zm.18 5.56A15.7 15.7 0 0 0 15.92 16h3a8 8 0 0 1-4.38 3.56ZM16.36 14a17 17 0 0 0 0-4h3.38a8 8 0 0 1 0 4h-3.38Z";
    private const string CheckPath = "M9 16.17 4.83 12l-1.42 1.41L9 19 21 7l-1.41-1.41L9 16.17Z";

    private static PathIcon Glyph(string path, IBrush color, double size) => new()
    {
        Data = Geometry.Parse(path), Foreground = color, Width = size, Height = size,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    private void DrawSettings()
    {
        var preferences = new StackPanel { Spacing = 14 };
        root.Children.Add(Card(preferences, 26));
        preferences.Children.Add(Label("Настройки", 26, TextColor, true));
        preferences.Children.Add(Label(view.Account!.Login, 14, Muted));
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
        preferences.Children.Add(Button("Устройства", () => DoAsync(async () =>
        {
            var devices = await controller.DevicesAsync(lifetime.Token);
            await DeviceDialog(devices);
        })));
        preferences.Children.Add(Button("Поддержка и конфиденциальность", () => MessageDialog("О сервисе",
            "Для помощи обратитесь к администратору сервиса. Соблюдайте применимое законодательство. " +
            "Мы храним данные аккаунта, устройства и события подключения для работы VPN. Содержимое трафика не сохраняется.")));
        preferences.Children.Add(Button("Выйти из аккаунта", () => DoAsync(async () =>
        {
            SavePreferred(null);
            await controller.LogoutAsync(lifetime.Token);
        })));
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
            Padding = new Thickness(14, 9), MinHeight = 38, BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
            Background = Brush.Parse("#272034"), BorderBrush = PanelStroke, Foreground = TextColor,
        };
        if (primary)
        {
            button.Background = Lavender;
            button.BorderBrush = Lavender;
            button.Foreground = Brush.Parse("#211631");
            button.FontWeight = FontWeight.SemiBold;
            button.MinHeight = 48;
            var hover = Brush.Parse("#E5D6FF");
            button.Resources["ButtonBackgroundPointerOver"] = hover;
            button.Resources["ButtonBorderBrushPointerOver"] = hover;
            button.Resources["ButtonForegroundPointerOver"] = button.Foreground;
            button.Resources["ButtonBackgroundPressed"] = Brush.Parse("#C3A8F5");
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

    private static Control Field(string title, TextBox input)
    {
        input.MinHeight = 46;
        input.Padding = new Thickness(12, 8);
        input.Background = Brush.Parse("#15111F");
        input.BorderBrush = PanelStroke;
        input.Foreground = TextColor;
        input.CornerRadius = new CornerRadius(9);
        return new StackPanel
        {
            Spacing = 7, Children = { Label(title, 13, TextColor, true), input },
        };
    }

    private static Border Card(Control content, double padding = 22) => new()
    {
        Child = content, Background = PanelColor, BorderBrush = PanelStroke, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(24), Padding = new Thickness(padding),
    };
}
