using Avalonia.Media;
using Avalonia.Styling;

namespace LoreVpn.App;

/// <summary>Colour roles of the desktop client. Dark terminal and daylight palettes with configurable accents.</summary>
internal sealed record Palette
{
    public required bool Light { get; init; }
    public required Color Bg { get; init; }
    public required Color Bar { get; init; }
    public required Color Panel { get; init; }
    public required Color PanelAlt { get; init; }
    public required Color Stroke { get; init; }
    public required Color StrokeStrong { get; init; }
    public required Color Text { get; init; }
    public required Color Muted { get; init; }
    public required Color Accent { get; init; }
    public required Color AccentSoft { get; init; }
    public required Color AccentStroke { get; init; }
    public required Color Good { get; init; }
    public required Color GoodSoft { get; init; }
    public required Color GoodStroke { get; init; }
    public required Color Warn { get; init; }
    public required Color WarnSoft { get; init; }
    public required Color ErrorText { get; init; }
    public required Color ErrorSoft { get; init; }
    public required Color ErrorStroke { get; init; }
    public required Color Primary { get; init; }
    public required Color PrimaryHover { get; init; }
    public required Color PrimaryPressed { get; init; }
    public required Color PrimaryInk { get; init; }
    public required Color Button { get; init; }
    public required Color ButtonHover { get; init; }
    public required Color ButtonPressed { get; init; }
    public required Color Input { get; init; }
    public required Color Track { get; init; }
    public required Color HeroA { get; init; }
    public required Color HeroB { get; init; }
    public required Color HeroStroke { get; init; }
    public required Color[] HaloIdle { get; init; }
    public required Color[] HaloBusy { get; init; }
    public required Color[] HaloGood { get; init; }
    public required Color[] HaloWarn { get; init; }

    public ThemeVariant Variant => Light ? ThemeVariant.Light : ThemeVariant.Dark;

    private static Color C(string hex) => Color.Parse(hex);

    public static readonly Palette Dark = new()
    {
        Light = false,
        Bg = C("#080C0E"), Bar = C("#0C1114"), Panel = C("#101619"), PanelAlt = C("#141D20"),
        Stroke = C("#263438"), StrokeStrong = C("#4B6661"),
        Text = C("#E1EBE6"), Muted = C("#91A49D"),
        Accent = C("#42E8A0"), AccentSoft = C("#142B23"), AccentStroke = C("#326B55"),
        Good = C("#42E8A0"), GoodSoft = C("#142B23"), GoodStroke = C("#326B55"),
        Warn = C("#F3C3A8"), WarnSoft = C("#3A2A26"),
        ErrorText = C("#FFD0DE"), ErrorSoft = C("#392632"), ErrorStroke = C("#614050"),
        Primary = C("#42E8A0"), PrimaryHover = C("#71F4B7"), PrimaryPressed = C("#2BBE82"), PrimaryInk = C("#081710"),
        Button = C("#182124"), ButtonHover = C("#20302D"), ButtonPressed = C("#111B19"),
        Input = C("#0A1012"), Track = C("#263438"),
        HeroA = C("#10191A"), HeroB = C("#101619"), HeroStroke = C("#30463D"),
        HaloIdle = [C("#233832"), C("#101619"), C("#49655D")],
        HaloBusy = [C("#244738"), C("#101619"), C("#42E8A0")],
        HaloGood = [C("#1A3F2E"), C("#101619"), C("#42E8A0")],
        HaloWarn = [C("#57382F"), C("#2B1F25"), C("#B9806A")],
    };

    public Palette WithAccent(Color color)
    {
        static Color Mix(Color a, Color b, double t) => Color.FromRgb(
            (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t),
            (byte)(a.B + (b.B - a.B) * t));
        static double Luminance(Color c)
        {
            static double Linear(byte v) { var s = v / 255.0; return s <= .04045 ? s / 12.92 : Math.Pow((s + .055) / 1.055, 2.4); }
            return .2126 * Linear(c.R) + .7152 * Linear(c.G) + .0722 * Linear(c.B);
        }
        var accent = color;
        for (var i = 0; i < 20 && (Math.Max(Luminance(accent), Luminance(Panel)) + .05) /
            (Math.Min(Luminance(accent), Luminance(Panel)) + .05) < 4.5; i++)
            accent = Mix(accent, Light ? Colors.Black : Colors.White, .12);
        var ink = Luminance(accent) > .179 ? Colors.Black : Colors.White;
        return this with {
            Accent = accent, AccentSoft = Mix(Panel, accent, .10), AccentStroke = Mix(Panel, accent, .45),
            Primary = accent, PrimaryHover = Mix(accent, Colors.White, .06),
            PrimaryPressed = Mix(accent, Colors.Black, .10), PrimaryInk = ink,
            HaloBusy = [Mix(Panel, accent, .24), Panel, accent],
        };
    }

    public static readonly Palette Day = new()
    {
        Light = true,
        Bg = C("#F3F0F9"), Bar = C("#FBFAFE"), Panel = C("#FFFFFF"), PanelAlt = C("#F7F4FC"),
        Stroke = C("#E4DCF0"), StrokeStrong = C("#B9A5E3"),
        Text = C("#1F1830"), Muted = C("#6E6383"),
        Accent = C("#6D4FC2"), AccentSoft = C("#EEE7FC"), AccentStroke = C("#9F86DC"),
        Good = C("#1F8A55"), GoodSoft = C("#E2F5EA"), GoodStroke = C("#8ED1AC"),
        Warn = C("#B4562A"), WarnSoft = C("#FCEBE2"),
        ErrorText = C("#A3324F"), ErrorSoft = C("#FDE8EE"), ErrorStroke = C("#F2BFCD"),
        Primary = C("#2F9E68"), PrimaryHover = C("#2A8F5E"), PrimaryPressed = C("#247E52"), PrimaryInk = C("#FFFFFF"),
        Button = C("#F1ECFA"), ButtonHover = C("#E7DFF7"), ButtonPressed = C("#DDD3F2"),
        Input = C("#FBFAFE"), Track = C("#E5DDF2"),
        HeroA = C("#FFFFFF"), HeroB = C("#F4EEFF"), HeroStroke = C("#E0D5F3"),
        HaloIdle = [C("#F1EAFD"), C("#E0D3F7"), C("#CDBDEB")],
        HaloBusy = [C("#ECE4FF"), C("#D6C8F8"), C("#A88FE6")],
        HaloGood = [C("#E4F6EC"), C("#C9EBD7"), C("#8ED1AC")],
        HaloWarn = [C("#FDEDE4"), C("#F6D6C6"), C("#E8A88A")],
    };
}

/// <summary>The user's colour scheme choice: "dark", "light" or "system". Stored next to the other settings.</summary>
internal static class ThemeChoice
{
    public const string DarkMode = "dark", LightMode = "light", SystemMode = "system";
    private static string FilePath => Path.Combine(Settings.Data, "theme");

    public static string Load()
    {
        try
        {
            var value = File.Exists(FilePath) ? File.ReadAllText(FilePath).Trim() : "";
            return value is LightMode or SystemMode ? value : DarkMode;
        }
        catch (IOException) { return DarkMode; }
        catch (UnauthorizedAccessException) { return DarkMode; }
    }

    public static void Save(string value)
    {
        try
        {
            Directory.CreateDirectory(Settings.Data);
            File.WriteAllText(FilePath, value);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Russian names and two-letter codes for the countries the servers are usually in.</summary>
internal static class Countries
{
    private static readonly Dictionary<string, (string Name, string Code)> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Germany"] = ("Германия", "DE"), ["Netherlands"] = ("Нидерланды", "NL"), ["Finland"] = ("Финляндия", "FI"),
        ["Poland"] = ("Польша", "PL"), ["Sweden"] = ("Швеция", "SE"), ["Austria"] = ("Австрия", "AT"),
        ["France"] = ("Франция", "FR"), ["United Kingdom"] = ("Великобритания", "GB"), ["UK"] = ("Великобритания", "GB"),
        ["United States"] = ("США", "US"), ["USA"] = ("США", "US"), ["Latvia"] = ("Латвия", "LV"),
        ["Lithuania"] = ("Литва", "LT"), ["Estonia"] = ("Эстония", "EE"), ["Turkey"] = ("Турция", "TR"),
        ["Türkiye"] = ("Турция", "TR"), ["Kazakhstan"] = ("Казахстан", "KZ"), ["Russia"] = ("Россия", "RU"),
        ["Switzerland"] = ("Швейцария", "CH"), ["Czechia"] = ("Чехия", "CZ"), ["Czech Republic"] = ("Чехия", "CZ"),
        ["Spain"] = ("Испания", "ES"), ["Italy"] = ("Италия", "IT"), ["Moldova"] = ("Молдова", "MD"),
        ["Armenia"] = ("Армения", "AM"), ["Georgia"] = ("Грузия", "GE"), ["Serbia"] = ("Сербия", "RS"),
        ["Bulgaria"] = ("Болгария", "BG"), ["Romania"] = ("Румыния", "RO"), ["Hungary"] = ("Венгрия", "HU"),
        ["Norway"] = ("Норвегия", "NO"), ["Denmark"] = ("Дания", "DK"), ["Japan"] = ("Япония", "JP"),
        ["Singapore"] = ("Сингапур", "SG"), ["Ukraine"] = ("Украина", "UA"), ["Belarus"] = ("Беларусь", "BY"),
        ["Israel"] = ("Израиль", "IL"), ["Canada"] = ("Канада", "CA"), ["Ireland"] = ("Ирландия", "IE"),
        ["Belgium"] = ("Бельгия", "BE"), ["Portugal"] = ("Португалия", "PT"), ["Greece"] = ("Греция", "GR"),
        ["Cyprus"] = ("Кипр", "CY"), ["Hong Kong"] = ("Гонконг", "HK"), ["Luxembourg"] = ("Люксембург", "LU"),
    };

    public static string Name(string country) =>
        Known.TryGetValue(country.Trim(), out var known) ? known.Name : country;

    public static string Code(string country)
    {
        if (Known.TryGetValue(country.Trim(), out var known)) return known.Code;
        var letters = new string(country.Where(char.IsLetter).Take(2).ToArray());
        return letters.Length == 0 ? "··" : letters.ToUpperInvariant();
    }
}
