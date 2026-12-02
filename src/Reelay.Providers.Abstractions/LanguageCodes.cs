using System.Globalization;

namespace Reelay.Providers.Abstractions;

/// <summary>Normalises provider language labels ("English", "Español", "eng", "ger", "pt-BR") to ISO 639-1.</summary>
public static class LanguageCodes
{
    // English name, native name(s) and ISO 639-2 (B and T) codes of the languages providers commonly list.
    private static readonly (string Code, string[] Names)[] Table =
    [
        ("en", ["english", "eng"]),
        ("es", ["spanish", "español", "espanol", "castellano", "latino", "spa"]),
        ("fr", ["french", "français", "francais", "fre", "fra"]),
        ("de", ["german", "deutsch", "ger", "deu"]),
        ("it", ["italian", "italiano", "ita"]),
        ("pt", ["portuguese", "português", "portugues", "brazilian", "por"]),
        ("nl", ["dutch", "nederlands", "flemish", "dut", "nld"]),
        ("ru", ["russian", "русский", "rus"]),
        ("uk", ["ukrainian", "українська", "ukr"]),
        ("pl", ["polish", "polski", "pol"]),
        ("cs", ["czech", "čeština", "cestina", "cze", "ces"]),
        ("sk", ["slovak", "slovenčina", "slo", "slk"]),
        ("sl", ["slovenian", "slovene", "slovenščina", "slv"]),
        ("hu", ["hungarian", "magyar", "hun"]),
        ("ro", ["romanian", "română", "romana", "rum", "ron"]),
        ("bg", ["bulgarian", "български", "bul"]),
        ("el", ["greek", "ελληνικά", "gre", "ell"]),
        ("tr", ["turkish", "türkçe", "turkce", "tur"]),
        ("ar", ["arabic", "العربية", "اَلْعَرَبِيَّةُ", "ara"]),
        ("he", ["hebrew", "עברית", "heb"]),
        ("fa", ["persian", "farsi", "فارسی", "per", "fas"]),
        ("ur", ["urdu", "اردو", "اُردُو", "urd"]),
        ("hi", ["hindi", "हिन्दी", "हिंदी", "hin"]),
        ("bn", ["bengali", "bangla", "বাংলা", "ben"]),
        ("ta", ["tamil", "தமிழ்", "tam"]),
        ("te", ["telugu", "తెలుగు", "tel"]),
        ("kn", ["kannada", "ಕನ್ನಡ", "kan"]),
        ("ml", ["malayalam", "മലയാളം", "mal"]),
        ("mr", ["marathi", "मराठी", "mar"]),
        ("pa", ["punjabi", "ਪੰਜਾਬੀ", "pan"]),
        ("zh", ["chinese", "中文", "简体中文", "繁體中文", "mandarin", "cantonese", "chi", "zho"]),
        ("ja", ["japanese", "日本語", "jpn"]),
        ("ko", ["korean", "한국어", "kor"]),
        ("vi", ["vietnamese", "tiếng việt", "vie"]),
        ("th", ["thai", "ไทย", "tha"]),
        ("id", ["indonesian", "bahasa indonesia", "ind"]),
        ("ms", ["malay", "bahasa melayu", "may", "msa"]),
        ("tl", ["filipino", "tagalog", "fil", "tgl"]),
        ("sv", ["swedish", "svenska", "swe"]),
        ("no", ["norwegian", "norsk", "nor", "nob", "nb"]),
        ("da", ["danish", "dansk", "dan"]),
        ("fi", ["finnish", "suomi", "fin"]),
        ("is", ["icelandic", "íslenska", "ice", "isl"]),
        ("et", ["estonian", "eesti", "est"]),
        ("lv", ["latvian", "latviešu", "lav"]),
        ("lt", ["lithuanian", "lietuvių", "lit"]),
        ("hr", ["croatian", "hrvatski", "hrv"]),
        ("sr", ["serbian", "српски", "srpski", "srp"]),
        ("bs", ["bosnian", "bosanski", "bos"]),
        ("mk", ["macedonian", "македонски", "mac", "mkd"]),
        ("sq", ["albanian", "shqip", "alb", "sqi"]),
        ("ca", ["catalan", "català", "cat"]),
        ("eu", ["basque", "euskara", "baq", "eus"]),
        ("gl", ["galician", "galego", "glg"]),
        ("cy", ["welsh", "cymraeg", "wel", "cym"]),
        ("ga", ["irish", "gaeilge", "gle"]),
        ("ka", ["georgian", "ქართული", "geo", "kat"]),
        ("hy", ["armenian", "հայերեն", "arm", "hye"]),
        ("az", ["azerbaijani", "azərbaycan", "aze"]),
        ("kk", ["kazakh", "қазақ", "kaz"]),
        ("sw", ["swahili", "kiswahili", "swa"]),
        ("af", ["afrikaans", "afr"]),
    ];

    private static readonly Dictionary<string, string> Lookup = BuildLookup();

    /// <summary>
    /// ISO 639-1 code for a language label or code; otherwise the label lowercased (e.g. "und").
    /// Region suffixes are dropped ("pt-BR" → "pt", "English (US)" → "en", "English [CC]" → "en").
    /// </summary>
    public static string Normalize(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
            return "und";

        var cleaned = label.Trim().ToLowerInvariant();
        if (Lookup.TryGetValue(cleaned, out var code))
            return code;

        // "English (US)", "English - SDH", "Spanish [Latin]", "pt-BR", "en_us", "English 2"
        var head = cleaned.Split(['(', '[', ' ', '-', '_', ','], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (head is not null && Lookup.TryGetValue(head, out code))
            return code;

        if (head is { Length: 2 } && head.All(char.IsAsciiLetterLower))
            return head;

        return cleaned;
    }

    /// <summary>ISO 639-1 code for a language label or code; null when it doesn't map to one ("Original audio").</summary>
    public static string? ToIsoCode(string? label) => Normalize(label) is { Length: 2 } code ? code : null;

    /// <summary>Normalised, distinct codes; entries may themselves be lists ("en,de" from ini/env).</summary>
    public static IReadOnlyList<string> NormalizeList(IEnumerable<string>? values) =>
        (values ?? [])
            .SelectMany(v => (v ?? string.Empty).Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(Normalize)
            .Distinct()
            .ToList();

    private static Dictionary<string, string> BuildLookup()
    {
        var lookup = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (code, names) in Table)
        {
            lookup[code] = code;
            foreach (var name in names)
                lookup[name.ToLowerInvariant()] = code;
        }

        // Anything else the runtime knows (not available in invariant-globalization mode; the table covers the usual ones).
        try
        {
            foreach (var culture in CultureInfo.GetCultures(CultureTypes.NeutralCultures))
            {
                var two = culture.TwoLetterISOLanguageName;
                if (two.Length != 2 || culture.Equals(CultureInfo.InvariantCulture))
                    continue;
                lookup.TryAdd(culture.EnglishName.ToLowerInvariant(), two);
                lookup.TryAdd(culture.NativeName.ToLowerInvariant(), two);
                lookup.TryAdd(culture.ThreeLetterISOLanguageName.ToLowerInvariant(), two);
            }
        }
        catch (CultureNotFoundException)
        {
        }

        return lookup;
    }
}
