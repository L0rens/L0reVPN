using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Notifications;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LoreVpn.Core;

namespace LoreVpn.App;

internal sealed class MainWindow : Window
{
    private static readonly IBrush BackgroundColor = Brush.Parse("#14121D");
    private static readonly IBrush PanelColor = Brush.Parse("#241F32");
    private static readonly IBrush TextColor = Brush.Parse("#F4EDF7");
    private static readonly IBrush Muted = Brush.Parse("#C3BAD0");
    private static readonly IBrush Mint = Brush.Parse("#B9D7AA");
    private static readonly Lazy<Bitmap> Tai = new(() =>
    {
        using var stream = typeof(MainWindow).Assembly.GetManifestResourceStream("L0reVPN.Tai.webp")
            ?? throw new InvalidOperationException("Tai artwork is missing.");
        return new Bitmap(stream);
    });

    private readonly VpnController controller;
    private readonly WindowNotificationManager notices;
    private VpnStage lastNotice;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(25) };
    private readonly StackPanel root = new() { Spacing = 16, Margin = new Thickness(24) };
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
        Width = 560;
        Height = 750;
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
        var top = new Grid { ColumnDefinitions = new("*,Auto") };
        top.Children.Add(Label("L0reVPN", 27, Mint, true));
        if (view.Account is not null)
        {
            var settings = Button(screen == "home" ? "Настройки" : "Назад", () =>
            {
                screen = screen == "home" ? "settings" : "home";
                Draw();
                return Task.CompletedTask;
            });
            Grid.SetColumn(settings, 1);
            top.Children.Add(settings);
        }
        root.Children.Add(top);

        if (view.Message is { } message)
            root.Children.Add(Label(message, 14, Brush.Parse("#FFBEC8")));
        if (view.Account is null)
        {
            DrawAuth();
        }
        else if (screen == "settings")
        {
            DrawSettings();
        }
        else
        {
            DrawHome();
        }
    }

    private void DrawAuth()
    {
        var fields = new StackPanel { Spacing = 12 };
        root.Children.Add(TaiPanel(Label("Вход в VPN", 29, TextColor, true)));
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
        fields.Children.Add(Button("Войти", () => DoAsync(async () =>
        {
            var entered = password.Text ?? "";
            password.Clear();
            await controller.LoginAsync(address, login, entered, lifetime.Token);
            if (controller.Current.Account is not null && string.IsNullOrWhiteSpace(Settings.ConfiguredOrigin) &&
                VpnApi.ParseOrigin(address) is { } originUrl)
                Settings.SaveOrigin(originUrl.ToString());
        }), true));

        root.Children.Add(Card(fields));
    }

    private void DrawHome()
    {
        var nodes = view.Nodes ?? [];
        if (selected is null || !nodes.Any(node => node.Id == selected))
            selected = nodes.FirstOrDefault(node => node.Status == "online")?.Id;
        var active = view.Stage == VpnStage.Connected;
        var inProgress = view.Stage is VpnStage.Connecting or VpnStage.Disconnecting or VpnStage.Reconnecting;
        var heading = view.Stage switch
        {
            VpnStage.Connected => "Подключён",
            VpnStage.Connecting => "Подключаемся…",
            VpnStage.Disconnecting => "Отключаемся…",
            VpnStage.Reconnecting => "Переподключение…",
            VpnStage.SubscriptionExpired => "VIP недоступен",
            VpnStage.ServerUnavailable => "Сервер недоступен",
            VpnStage.Error => "Ошибка VPN",
            _ => "VPN отключён",
        };
        var hero = new StackPanel { Spacing = 10 };
        hero.Children.Add(Label(heading, 26, active ? Mint : TextColor, true));
        var subscription = view.Subscription;
        var vipStatus = subscription?.Status switch
        {
            "active" => "VIP активен",
            "expired" => "Срок VIP истёк",
            "suspended" => "VIP приостановлен",
            "cancelled" => "VIP отменён",
            _ => "VIP ожидает активации",
        };
        hero.Children.Add(Label(vipStatus + (subscription?.ExpiresAt is { } expires ? $" · до {expires.LocalDateTime:d}" : ""), 14, Muted));
        if (view.ConnectedAt is { } since)
            hero.Children.Add(Label($"Подключён с {since.LocalDateTime:t}", 14, Muted));
        var power = Button(active ? "Отключиться" : "Подключиться", () => DoAsync(async () =>
        {
            if (view.Stage == VpnStage.Connected)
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
        power.IsEnabled = !busy && !inProgress && (active || (selected is not null && subscription?.Active == true));
        root.Children.Add(Card(new StackPanel
        {
            Spacing = 14,
            Children = { TaiHeader(hero), power },
        }));

        var header = new Grid { ColumnDefinitions = new("*,Auto") };
        header.Children.Add(Label("Серверы", 20, TextColor, true));
        var refresh = Button("Обновить", () => DoAsync(() => controller.RefreshAsync(lifetime.Token)));
        Grid.SetColumn(refresh, 1);
        header.Children.Add(refresh);
        root.Children.Add(header);
        if (nodes.Count == 0) root.Children.Add(Label("Доступных серверов пока нет.", 14, Muted));
        foreach (var node in nodes)
        {
            var online = node.Status == "online";
            var row = new StackPanel { Spacing = 5, HorizontalAlignment = HorizontalAlignment.Stretch };
            row.Children.Add(Label(node.Name + (selected == node.Id ? "   ✓" : ""), 17, TextColor, true));
            var ping = node.PingMs.HasValue ? $"{node.PingMs} мс" : "—";
            var load = node.LoadPercent.HasValue ? $"{node.LoadPercent}%" : "—";
            row.Children.Add(Label($"{node.City}, {node.Country}   ·   {ping}" +
                (online ? "" : "   ·   Недоступен"), 13, Muted));
            var users = node.ConnectedUsers?.ToString() ?? "—";
            row.Children.Add(Label($"Нагрузка: {load}   ·   Пользователи: {users}", 13, Muted));
            var item = Button(row, async () =>
            {
                if (!online || selected == node.Id) return;
                selected = node.Id;
                if (view.Stage == VpnStage.Connected)
                {
                    await DoAsync(() => controller.ConnectAsync(node.Id, lifetime.Token));
                    if (controller.Current.Stage == VpnStage.Connected) SavePreferred(node.Id);
                }
                else Draw();
            });
            item.IsEnabled = !busy && !inProgress && online;
            item.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            item.Background = selected == node.Id ? Brush.Parse("#343D38") : PanelColor;
            root.Children.Add(item);
        }
    }

    private static Border TaiPanel(Control content) => new()
    {
        Padding = new Thickness(18, 8, 8, 8),
        Background = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.Parse("#30263C"), 0),
                new GradientStop(Color.Parse("#403449"), 1),
            },
        },
        CornerRadius = new CornerRadius(18),
        Child = TaiHeader(content),
    };

    private static Grid TaiHeader(Control content)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,160"), ColumnSpacing = 10 };
        content.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(content);
        var portrait = new Image
        {
            Name = "TaiMascot",
            Source = Tai.Value,
            Width = 160,
            Height = 170,
            Stretch = Stretch.Uniform,
            IsHitTestVisible = false,
        };
        Grid.SetColumn(portrait, 1);
        grid.Children.Add(portrait);
        return grid;
    }

    private void DrawSettings()
    {
        root.Children.Add(Label("Настройки", 24, TextColor, true));
        root.Children.Add(Label(view.Account!.Login, 14, Muted));
        if (OperatingSystem.IsWindows())
        {
            var auto = new CheckBox { Content = "Запускать при входе в Windows", IsChecked = Settings.AutoStartEnabled() };
            auto.IsCheckedChanged += (_, _) => { if (OperatingSystem.IsWindows()) Settings.AutoStart(auto.IsChecked == true); };
            root.Children.Add(auto);
        }
        else
        {
            var auto = new CheckBox { Content = "Запускать при входе", IsChecked = Settings.LinuxAutoStartEnabled };
            auto.IsCheckedChanged += (_, _) => Settings.LinuxAutoStart(auto.IsChecked == true);
            root.Children.Add(auto);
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
        root.Children.Add(restore);
        root.Children.Add(Button("Устройства", () => DoAsync(async () =>
        {
            var devices = await controller.DevicesAsync(lifetime.Token);
            await DeviceDialog(devices);
        })));
        root.Children.Add(Button("Поддержка и конфиденциальность", () => MessageDialog("О сервисе",
            "Для помощи обратитесь к администратору сервиса. Соблюдайте применимое законодательство. " +
            "Мы храним данные аккаунта, устройства и события подключения для работы VPN. Содержимое трафика не сохраняется.")));
        root.Children.Add(Button("Выйти из аккаунта", () => DoAsync(async () =>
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
        try { await action(); }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or OperationCanceledException)
        { view = controller.Current with { Message = "Не удалось выполнить операцию." }; }
        finally
        {
            busy = false;
            if (view.Message is null) view = controller.Current;
            Draw();
        }
    }

    private Button Button(object content, Func<Task> click, bool primary = false)
    {
        var button = new Button
        {
            Content = content, IsEnabled = !busy, CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10), HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        if (primary)
        {
            button.Background = Mint;
            button.Foreground = BackgroundColor;
            button.FontWeight = FontWeight.SemiBold;
            button.MinHeight = 44;
        }
        button.Click += async (_, _) => await click();
        return button;
    }

    private static TextBlock Label(string value, double size, IBrush color, bool weight = false) => new()
    {
        Text = value, FontSize = size, Foreground = color, TextWrapping = TextWrapping.Wrap,
        FontWeight = weight ? FontWeight.SemiBold : FontWeight.Normal,
    };

    private static Control Field(string title, Control control) => new StackPanel
    {
        Spacing = 5, Children = { Label(title, 13, Muted), control },
    };

    private static Border Card(Control content) => new()
    {
        Child = content, Background = PanelColor, CornerRadius = new CornerRadius(16), Padding = new Thickness(18),
    };
}
