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
        var intro = Label("Лучше выбрать ярлык из меню — так сохранятся параметры запуска. Закрой старое окно и выйди из программы в трее, затем запусти её отсюда.", 13, B(P.Text));
        page.Children.Add(intro);
        var columns = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 18 };
        Grid.SetRow(columns, 1);
        page.Children.Add(columns);
        var list = new StackPanel { Spacing = 5 };
        var choices = new StackPanel { Spacing = 5 };
        var search = new TextBox { Watermark = "Найти приложение по названию или пути" };
        StyleInput(search);
        var found = LinuxLauncher.Installed().OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
            .Concat(RunningPrograms.List()).ToList();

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
            var path = Tech((LinuxLauncher.IsDesktop(entry.Path) ? "Ярлык  ·  " : "") + entry.Path, 10.5, B(P.Muted));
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
            var query = search.Text?.Trim() ?? "";
            var available = found.Where(x => !saved.Any(s => s.Path == x.Path) &&
                (x.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || x.Path.Contains(query, StringComparison.OrdinalIgnoreCase)));
            foreach (var section in available.GroupBy(x => LinuxLauncher.IsDesktop(x.Path)))
            {
                choices.Children.Add(Tech(section.Key ? "ИЗ МЕНЮ ПРИЛОЖЕНИЙ" : "ЗАПУЩЕННЫЕ ПРОЦЕССЫ", 11, B(P.Muted)));
                foreach (var entry in section)
                    choices.Children.Add(Row(entry, Button("Добавить", () => Add(entry))));
            }
            if (choices.Children.Count == 0) choices.Children.Add(Label("Нет подходящих программ.", 12, B(P.Muted)));
        }
        search.TextChanged += (_, _) => Filter();
        Filter();
        var browse = Button("Выбрать файл…", async () =>
        {
            try
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Программа Linux или ярлык .desktop" });
                if (files.Count == 0) return;
                var path = files[0].TryGetLocalPath();
                if (path is not null && SplitAppsList.Valid(path) && LinuxLauncher.IsDesktop(path))
                {
                    if (LinuxLauncher.Read(path) is { } desktop) await Add(new(path, desktop.Name));
                    else await MessageDialog("Ярлык", "Не могу запустить этот ярлык в группе VPN. Выбери исполняемый файл обычной Linux-версии.");
                    return;
                }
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
        var right = Column("ВЫБОР ПРОГРАММЫ", search, choices);
        Grid.SetColumn(right, 1);
        columns.Children.Add(right);
        var tip = Label("Steam · Чтобы пустить отдельную игру через VPN, укажи в её параметрах запуска " + SteamOption +
            "\nДля прямого подключения оставь параметры игры без изменений.", 12, B(P.Muted));
        Grid.SetRow(tip, 2);
        page.Children.Add(tip);
        return page;
    }

    internal static ProcessStartInfo SelectedStart(string path)
    {
        var info = new ProcessStartInfo(Runner) { UseShellExecute = false };
        if (LinuxLauncher.IsDesktop(path))
        {
            var app = LinuxLauncher.Read(path) ?? throw new IOException("invalid launcher");
            foreach (var arg in app.Arguments) info.ArgumentList.Add(arg);
            if (app.Directory is { } cwd) info.WorkingDirectory = cwd;
        }
        else info.ArgumentList.Add(path);
        return info;
    }

    private readonly HashSet<string> launching = new(StringComparer.Ordinal);

    private async Task StartSelected(ExcludedProgram entry)
    {
        if (!Connected || !controller.ActiveAppsOnly || !launching.Add(entry.Path)) return;
        try
        {
            if (!File.Exists(entry.Path))
            {
                await MessageDialog("Файл не найден", "Убери старую запись и добавь программу из меню справа. Для AppImage выбери сам файл .AppImage.");
                return;
            }
            var start = SelectedStart(entry.Path);
            var scope = $"lorevpn-{Guid.NewGuid():N}.scope";
            start.Environment["LOREVPN_LAUNCH_SCOPE"] = scope;
            using var child = Process.Start(start) ?? throw new IOException();
            await Task.Delay(2000);
            if (!Connected || !controller.ActiveAppsOnly || lifetime.IsCancellationRequested) return;
            if (child.HasExited && child.ExitCode != 0) throw new IOException();
            if (!LinuxLauncher.InScope(scope))
            {
                await MessageDialog("VPN для программы не подтверждён",
                    "В группе VPN нет запущенного приложения. Возможно, открылось старое окно. Полностью выйди из программы, включая трей, и запусти заново из L0reVPN.");
                return;
            }
            notices.Show(new Notification("Программа в группе VPN", entry.Name, NotificationType.Information));
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            await MessageDialog("Не удалось запустить", "Выбери ярлык из меню вместо служебного процесса. Проверь доступ к systemd --user и наличие nftables.");
        }
        finally { launching.Remove(entry.Path); }
    }
}
