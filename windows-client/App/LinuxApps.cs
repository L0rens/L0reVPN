using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Notifications;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using System.Diagnostics;

namespace LoreVpn.App;

internal sealed partial class MainWindow
{
    private static string OnlyAppsFile => Path.Combine(Settings.Data, "linux-apps-only");
    private const string Runner = "/usr/local/bin/lorevpn-run";
    private const string SteamOption = Runner + " %command%";

    private async Task ChangeMode(bool only)
    {
        if (controller.LinuxAppsOnly == only || IsConnecting || busy) return;
        try
        {
            Directory.CreateDirectory(Settings.Data);
            if (only) File.WriteAllText(OnlyAppsFile, "");
            else File.Delete(OnlyAppsFile);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            await MessageDialog("Раздельный туннель", "Не удалось записать режим в настройки.");
            return;
        }
        controller.LinuxAppsOnly = only;
        if (Connected) await DoAsync(() => controller.ReconnectAsync(lifetime.Token));
        else Draw();
    }

    private Control LinuxAppsPane()
    {
        var saved = SplitAppsList.Load();
        var page = new Grid { RowDefinitions = new("Auto,*,Auto"), RowSpacing = 12 };
        var intro = Label("Остальной трафик идёт напрямую. Полностью закрой нужную программу, включая трей, и запусти её отсюда. Дочерние процессы наследуют маршрут.", 13, B(P.Text));
        page.Children.Add(intro);
        var columns = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 18 };
        Grid.SetRow(columns, 1);
        page.Children.Add(columns);
        var list = new StackPanel { Spacing = 5 };
        var choices = new StackPanel { Spacing = 5 };
        var search = new TextBox { Watermark = "Поиск среди запущенных программ" };
        StyleInput(search);
        var found = RunningPrograms.List();

        Control Column(string caption, Control action, Control items)
        {
            var grid = new Grid { RowDefinitions = new("Auto,Auto,*"), RowSpacing = 7 };
            grid.Children.Add(Tech(caption, 11, B(P.Accent)));
            Grid.SetRow(action, 1);
            grid.Children.Add(action);
            var scroll = new ScrollViewer { Content = items, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            Grid.SetRow(scroll, 2);
            grid.Children.Add(scroll);
            return grid;
        }

        Control Row(ExcludedProgram entry, params Button[] actions)
        {
            var grid = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, Margin = new Thickness(0, 3) };
            var name = Label(entry.Name, 13, B(P.Text), true);
            var path = Tech(entry.Path, 10.5, B(P.Muted));
            foreach (var text in new[] { name, path })
            {
                text.TextWrapping = TextWrapping.NoWrap;
                text.TextTrimming = TextTrimming.CharacterEllipsis;
            }
            grid.Children.Add(new StackPanel { Children = { name, path }, VerticalAlignment = VerticalAlignment.Center });
            ToolTip.SetTip(grid, entry.Path);
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            foreach (var button in actions) bar.Children.Add(button);
            Grid.SetColumn(bar, 1);
            grid.Children.Add(bar);
            return grid;
        }

        Task Save(List<ExcludedProgram> entries)
        {
            try { SplitAppsList.Save(entries); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return MessageDialog("Приложения", "Не удалось сохранить список.");
            }
            Draw();
            return Task.CompletedTask;
        }

        Task Add(ExcludedProgram entry)
        {
            if (saved.Any(x => x.Path == entry.Path)) return MessageDialog("Приложения", "Уже в списке.");
            if (saved.Count >= SplitAppsList.MaxPrograms) return MessageDialog("Приложения", "Можно добавить до 64 программ.");
            return Save([.. saved, entry]);
        }

        foreach (var entry in saved)
        {
            var run = Button("Запустить", () => StartSelected(entry), true);
            run.IsEnabled = !busy && Connected && controller.ActiveAppsOnly;
            var remove = Button("Убрать", () => Save(saved.Where(x => x.Path != entry.Path).ToList()));
            ToolTip.SetTip(remove, "Удалить из списка. Уже запущенные копии сохранят маршрут до закрытия.");
            list.Children.Add(Row(entry, run, remove));
        }
        if (!Connected) list.Children.Add(Label("Сначала подключись к серверу на вкладке «Подключение».", 12, B(P.Warn)));
        if (saved.Count == 0) list.Children.Add(Label("Выбери программу справа или укажи исполняемый файл. Обычный запуск из меню останется прямым.", 12, B(P.Muted)));

        void Filter()
        {
            choices.Children.Clear();
            foreach (var entry in found.Where(x => !saved.Any(s => s.Path == x.Path) &&
                         x.Path.Contains(search.Text?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)))
                choices.Children.Add(Row(entry, Button("Добавить", () => Add(entry))));
            if (choices.Children.Count == 0) choices.Children.Add(Label("Нет подходящих программ.", 12, B(P.Muted)));
        }
        search.TextChanged += (_, _) => Filter();
        Filter();
        var browse = Button("Выбрать файл…", async () =>
        {
            try
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Исполняемый файл Linux" });
                if (files.Count == 0) return;
                var path = files[0].TryGetLocalPath();
                if (path is null || !SplitAppsList.Valid(path) || !File.Exists(path) || !OperatingSystem.IsLinux() ||
                    (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
                {
                    await MessageDialog("Приложения", "Выбери исполняемый файл Linux.");
                    return;
                }
                await Add(new ExcludedProgram(path, Path.GetFileName(path)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
            {
                await MessageDialog("Приложения", "Не удалось открыть файл. Проверь права доступа.");
            }
        });
        columns.Children.Add(Column($"МОИ ПРИЛОЖЕНИЯ / {saved.Count}", browse, list));
        var right = Column("СЕЙЧАС ЗАПУЩЕНЫ", search, choices);
        Grid.SetColumn(right, 1);
        columns.Children.Add(right);
        var tip = Label("Steam · Чтобы пустить отдельную игру через VPN, укажи в её параметрах запуска " + SteamOption +
            "\nДля прямого подключения оставь параметры игры без изменений.", 12, B(P.Muted));
        Grid.SetRow(tip, 2);
        page.Children.Add(tip);
        return page;
    }

    internal static ProcessStartInfo SelectedStart(string path) =>
        new(Runner) { UseShellExecute = false, ArgumentList = { path } };

    private async Task StartSelected(ExcludedProgram entry)
    {
        if (!Connected || !controller.ActiveAppsOnly) return;
        try
        {
            using var child = Process.Start(SelectedStart(entry.Path)) ?? throw new IOException();
            var exited = child.WaitForExitAsync();
            if (await Task.WhenAny(exited, Task.Delay(2000)) == exited && child.ExitCode != 0)
                throw new IOException();
            notices.Show(new Notification("Запуск через VPN", entry.Name, NotificationType.Information));
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            await MessageDialog("Не удалось запустить", "Проверь путь, установку lorevpn-run, nftables и доступ к systemd --user.");
        }
    }
}
