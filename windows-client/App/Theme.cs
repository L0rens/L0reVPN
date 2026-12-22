using Avalonia.Media;
using Avalonia.Styling;

namespace LoreVpn.App;

/// <summary>Colour roles of the dark-only desktop control plane.</summary>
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
        Bg = C("#0A0C0D"), Bar = C("#0D1011"), Panel = C("#121516"), PanelAlt = C("#181C1D"),
        Stroke = C("#2A3031"), StrokeStrong = C("#4E5A59"),
        Text = C("#F1F4F2"), Muted = C("#A5B0AE"),
        Accent = C("#9DFB68"), AccentSoft = C("#1C2A1C"), AccentStroke = C("#587A46"),
        Good = C("#9DFB68"), GoodSoft = C("#1C2A1C"), GoodStroke = C("#587A46"),
        Warn = C("#F4BA78"), WarnSoft = C("#33271B"),
        ErrorText = C("#FF9CA5"), ErrorSoft = C("#301D22"), ErrorStroke = C("#684047"),
        Primary = C("#9DFB68"), PrimaryHover = C("#B5FF8C"), PrimaryPressed = C("#7FCB53"), PrimaryInk = C("#101A0E"),
        Button = C("#191E1F"), ButtonHover = C("#252D2B"), ButtonPressed = C("#151B19"),
        Input = C("#0D1011"), Track = C("#2A3031"),
        HeroA = C("#131815"), HeroB = C("#121516"), HeroStroke = C("#3C5346"),
        HaloIdle = [C("#24322A"), C("#121516"), C("#587A46")],
        HaloBusy = [C("#28412D"), C("#121516"), C("#9DFB68")],
        HaloGood = [C("#24322A"), C("#121516"), C("#9DFB68")],
        HaloWarn = [C("#443224"), C("#281F19"), C("#F4BA78")],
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
            Good = accent, GoodSoft = Mix(Panel, accent, .10), GoodStroke = Mix(Panel, accent, .45),
            HeroA = Mix(Panel, accent, .025), HeroStroke = Mix(Panel, accent, .25),
            HaloGood = [Mix(Panel, accent, .24), Panel, accent],
            Primary = accent, PrimaryHover = Mix(accent, Colors.White, .06),
            PrimaryPressed = Mix(accent, Colors.Black, .10), PrimaryInk = ink,
            HaloBusy = [Mix(Panel, accent, .24), Panel, accent],
        };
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

    public static string? FlagCode(string country)
    {
        if (Known.TryGetValue(country.Trim(), out var known)) return known.Code;
        foreach (var item in Known.Values)
            if (string.Equals(item.Name, country.Trim(), StringComparison.OrdinalIgnoreCase))
                return item.Code;
        var raw = country.Trim();
        return raw.Length == 2 ? raw.ToUpperInvariant() : null;
    }

    public static string Code(string country)
    {
        if (FlagCode(country) is { } code) return code;
        var letters = new string(country.Where(char.IsLetter).Take(2).ToArray());
        return letters.Length == 0 ? "··" : letters.ToUpperInvariant();
    }
}
