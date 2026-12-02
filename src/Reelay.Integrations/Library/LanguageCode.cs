using System.Globalization;

namespace Reelay.Integrations.Library;

/// <summary>
/// Turns language labels (<c>eng</c>, <c>en-US</c>, <c>English</c>, <c>Polski</c>, <c>dut</c>) into ISO 639-1
/// codes (<c>en</c>, <c>pl</c>, <c>nl</c>) using the runtime's culture data.
/// </summary>
public static class LanguageCode
{
    // ISO 639-2/B codes that differ from the 639-2/T codes .NET knows; common in playlists.
    private static readonly Dictionary<string, string> BibliographicToTerminology = new(StringComparer.OrdinalIgnoreCase)
    {
        ["alb"] = "sqi", ["arm"] = "hye", ["baq"] = "eus", ["bur"] = "mya", ["chi"] = "zho",
        ["cze"] = "ces", ["dut"] = "nld", ["fre"] = "fra", ["geo"] = "kat", ["ger"] = "deu",
        ["gre"] = "ell", ["ice"] = "isl", ["mac"] = "mkd", ["mao"] = "mri", ["may"] = "msa",
        ["per"] = "fas", ["rum"] = "ron", ["slo"] = "slk", ["tib"] = "bod", ["wel"] = "cym",
    };

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Lookup = new(BuildLookup);

    /// <summary>ISO 639-1 code, or null when not recognised.</summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var text = value.Trim();
        var primary = text.Split('-', '_')[0];
        foreach (var candidate in new[] { text, primary })
        {
            var key = candidate.ToLowerInvariant();
            if (BibliographicToTerminology.TryGetValue(key, out var terminology))
                key = terminology;
            if (Lookup.Value.TryGetValue(key, out var code))
                return code;
        }

        // Without culture data (invariant globalization) a two-letter tag is all that can be trusted.
        return primary.Length == 2 && primary.All(char.IsAsciiLetter) ? primary.ToLowerInvariant() : null;
    }

    public static IReadOnlyList<string> NormalizeAll(IEnumerable<string>? values) =>
        [.. (values ?? []).Select(Normalize).OfType<string>().Distinct()];

    private static IReadOnlyDictionary<string, string> BuildLookup()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.NeutralCultures))
        {
            var code = culture.TwoLetterISOLanguageName;
            if (code.Length != 2)
                continue;
            foreach (var key in new[] { code, culture.ThreeLetterISOLanguageName, culture.EnglishName, culture.NativeName, culture.DisplayName })
                if (!string.IsNullOrWhiteSpace(key))
                    map.TryAdd(key.Trim(), code);
        }
        return map;
    }
}
