namespace Reelay.Core.Infrastructure;

/// <summary>Loose language matching ("en" matches "en", "en-US", "eng", "English").</summary>
public static class Languages
{
    private static readonly Dictionary<string, string> ThreeToTwo = new(StringComparer.OrdinalIgnoreCase)
    {
        ["eng"] = "en", ["ger"] = "de", ["deu"] = "de", ["fre"] = "fr", ["fra"] = "fr", ["spa"] = "es",
        ["ita"] = "it", ["dut"] = "nl", ["nld"] = "nl", ["por"] = "pt", ["jpn"] = "ja", ["kor"] = "ko",
        ["chi"] = "zh", ["zho"] = "zh", ["rus"] = "ru", ["ara"] = "ar", ["hin"] = "hi", ["tur"] = "tr",
        ["pol"] = "pl", ["swe"] = "sv", ["nor"] = "no", ["dan"] = "da", ["fin"] = "fi", ["gre"] = "el",
        ["ell"] = "el", ["heb"] = "he", ["hun"] = "hu", ["cze"] = "cs", ["ces"] = "cs", ["rum"] = "ro",
        ["ron"] = "ro", ["ukr"] = "uk", ["vie"] = "vi", ["tha"] = "th", ["ind"] = "id",
    };

    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["english"] = "en", ["german"] = "de", ["deutsch"] = "de", ["french"] = "fr", ["spanish"] = "es",
        ["italian"] = "it", ["dutch"] = "nl", ["portuguese"] = "pt", ["japanese"] = "ja", ["korean"] = "ko",
        ["chinese"] = "zh", ["russian"] = "ru", ["arabic"] = "ar", ["turkish"] = "tr", ["polish"] = "pl",
    };

    /// <summary>Normalises to a lowercase ISO 639-1 code when recognisable, else the lowercase input.</summary>
    public static string Normalize(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return "und";
        var value = language.Trim().ToLowerInvariant();
        var basePart = value.Split('-', '_', ' ', '(')[0];
        if (basePart.Length == 2)
            return basePart;
        if (ThreeToTwo.TryGetValue(basePart, out var two))
            return two;
        if (Names.TryGetValue(basePart, out var named))
            return named;
        return value;
    }

    public static bool Matches(string? language, string wanted) =>
        string.Equals(Normalize(language), Normalize(wanted), StringComparison.Ordinal);

    /// <summary>Options lists may arrive as "en,de" from ini/env; split and normalise.</summary>
    public static IReadOnlyList<string> NormalizeList(IEnumerable<string>? values) =>
        (values ?? [])
            .SelectMany(v => (v ?? string.Empty).Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(Normalize)
            .Distinct()
            .ToList();
}
