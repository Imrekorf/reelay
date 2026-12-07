using System.Globalization;
using Reelay.Contracts;

namespace Reelay.Web.Services;

public static class Format
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    public static string Relative(DateTimeOffset? at)
    {
        if (at is null) return "—";
        var delta = DateTimeOffset.UtcNow - at.Value;
        var future = delta < TimeSpan.Zero;
        var d = future ? -delta : delta;
        string text = d.TotalSeconds < 45 ? "just now"
            : d.TotalMinutes < 1.5 ? "1 min"
            : d.TotalMinutes < 60 ? $"{(int)Math.Round(d.TotalMinutes)} min"
            : d.TotalHours < 24 ? $"{(int)Math.Round(d.TotalHours)} h"
            : d.TotalDays < 30 ? $"{(int)Math.Round(d.TotalDays)} d"
            : at.Value.ToLocalTime().ToString("yyyy-MM-dd", Culture);
        if (text == "just now" || d.TotalDays >= 30) return text;
        return future ? $"in {text}" : $"{text} ago";
    }

    public static string Absolute(DateTimeOffset? at) =>
        at is null ? "—" : at.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", Culture);

    public static string Bytes(double? bytes)
    {
        if (bytes is null or < 0) return "—";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = bytes.Value;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return value.ToString(unit == 0 ? "0" : value < 10 ? "0.0" : "0", Culture) + " " + units[unit];
    }

    public static string Speed(double? bytesPerSecond) => bytesPerSecond is null or <= 0 ? "—" : Bytes(bytesPerSecond) + "/s";

    public static string Duration(TimeSpan? span)
    {
        if (span is null) return "—";
        var t = span.Value.Duration();
        if (t.TotalSeconds < 1) return $"{t.TotalMilliseconds:0} ms";
        if (t.TotalMinutes < 1) return $"{t.TotalSeconds:0.#} s";
        if (t.TotalHours < 1) return $"{t.Minutes}m {t.Seconds:00}s";
        return $"{(int)t.TotalHours}h {t.Minutes:00}m";
    }

    public static string Milliseconds(double? ms) => ms is null ? "—" : Duration(TimeSpan.FromMilliseconds(ms.Value));

    public static string Percent(double? fraction) => fraction is null ? "—" : $"{Math.Clamp(fraction.Value, 0, 1) * 100:0}%";

    public static string Episode(int? season, int? episode) =>
        season is null ? "Movie" : episode is null ? $"S{season:00}" : $"S{season:00}E{episode:00}";

    public static string Date(DateOnly? date) => date?.ToString("d MMM yyyy", Culture) ?? "—";

    public static string Runtime(int? minutes) =>
        minutes is null or <= 0 ? "—" : minutes < 60 ? $"{minutes} min" : $"{minutes / 60}h {minutes % 60:00}m";

    public static string Kind(MediaKindDto kind) => kind == MediaKindDto.Movie ? "Movie" : "TV";

    public static string KindSegment(MediaKindDto kind) => kind.ToString().ToLowerInvariant();

    public static string TmdbUrl(MediaKindDto kind, int tmdbId) => $"https://www.themoviedb.org/{KindSegment(kind)}/{tmdbId}";

    public static string ImdbUrl(string imdbId) => $"https://www.imdb.com/title/{Uri.EscapeDataString(imdbId)}/";

    public static bool TryParseKind(string? segment, out MediaKindDto kind) =>
        Enum.TryParse(segment, ignoreCase: true, out kind) && Enum.IsDefined(kind);

    public static string Height(int? height) => height is null or <= 0 ? "—" : $"{height}p";

    /// <summary>Minimum qualities a request can ask for; 0 = any.</summary>
    public static readonly IReadOnlyList<(int Height, string Label)> QualityOptions =
        [(0, "Any quality"), (480, "480p or better"), (720, "720p or better"), (1080, "1080p or better"), (2160, "2160p (4K)")];

    /// <summary>A request's minimum quality; null = the configured default.</summary>
    public static string MinQuality(int? minHeight) => minHeight switch
    {
        null => "default (from settings)",
        0 => "any",
        var h => $"{h}p or better",
    };

    public static string Csv(IEnumerable<string>? values) => values is null ? "" : string.Join(',', values);

    public static IReadOnlyList<string> SplitCsv(string? csv) =>
        string.IsNullOrWhiteSpace(csv) ? [] : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
