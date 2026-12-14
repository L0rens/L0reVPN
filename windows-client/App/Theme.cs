using Avalonia.Media;
using Avalonia.Styling;

namespace LoreVpn.App;

/// <summary>Colour roles of the desktop client. Both palettes share the lavender / mint identity of L0reVPN.</summary>
internal sealed class Palette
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
        Bg = C("#13111B"), Bar = C("#17141F"), Panel = C("#1C1828"), PanelAlt = C("#221C30"),
        Stroke = C("#2F2740"), StrokeStrong = C("#6E5A96"),
        Text = C("#F6F0FC"), Muted = C("#A89CB9"),
        Accent = C("#D9C5FF"), AccentSoft = C("#2E2540"), AccentStroke = C("#7862A3"),
        Good = C("#9FE0B8"), GoodSoft = C("#1F3329"), GoodStroke = C("#4E9A71"),
        Warn = C("#F3C3A8"), WarnSoft = C("#3A2A26"),
        ErrorText = C("#FFD0DE"), ErrorSoft = C("#392632"), ErrorStroke = C("#614050"),
        Primary = C("#B5E5C5"), PrimaryHover = C("#C8EFD5"), PrimaryPressed = C("#9ED7B2"), PrimaryInk = C("#121A16"),
        Button = C("#262035"), ButtonHover = C("#2F2742"), ButtonPressed = C("#211B2E"),
        Input = C("#15111F"), Track = C("#3A3049"),
        HeroA = C("#2A2140"), HeroB = C("#1A1527"), HeroStroke = C("#3F3352"),
        HaloIdle = [C("#46365C"), C("#2A2039"), C("#5E4E78")],
        HaloBusy = [C("#433572"), C("#241D38"), C("#8F78C7")],
        HaloGood = [C("#2E5345"), C("#1D2A27"), C("#5FAE84")],
        HaloWarn = [C("#57382F"), C("#2B1F25"), C("#B9806A")],
    };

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
