using System.Globalization;
using System.Text.RegularExpressions;
using Reelay.Providers.Abstractions;

namespace Reelay.Providers.Support;

/// <summary>Building provider URLs from media ids and reading values out of signed stream URLs.</summary>
public static partial class MediaUrls
{
    [GeneratedRegex(@"(?<![0-9])(2160|1440|1080|720|576|480|360|240)p?(?![0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HeightInPath();

    /// <summary>Fills the movie or TV template depending on the media kind (see <see cref="FillTemplate"/>).</summary>
    public static string MediaPath(MediaRef media, string movieTemplate, string tvTemplate) =>
        FillTemplate(media.Kind == MediaKind.Movie ? movieTemplate : tvTemplate, media);

    /// <summary>Replaces <c>{tmdb}</c>, <c>{imdb}</c>, <c>{season}</c>, <c>{episode}</c>, <c>{title}</c> (escaped) and <c>{year}</c>.</summary>
    public static string FillTemplate(string template, MediaRef media) =>
        template
            .Replace("{tmdb}", Invariant(media.TmdbId), StringComparison.Ordinal)
            .Replace("{imdb}", media.ImdbId ?? string.Empty, StringComparison.Ordinal)
            .Replace("{season}", Invariant(media.Season), StringComparison.Ordinal)
            .Replace("{episode}", Invariant(media.Episode), StringComparison.Ordinal)
            .Replace("{title}", Uri.EscapeDataString(media.Title), StringComparison.Ordinal)
            .Replace("{year}", Invariant(media.Year), StringComparison.Ordinal);

    /// <summary>Joins a base URL and a relative path; an absolute http(s) path wins.</summary>
    public static Uri Combine(string baseUrl, string path)
    {
        if (Uri.TryCreate(path, UriKind.Absolute, out var absolute) && absolute.Scheme.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            return absolute;
        return new Uri(baseUrl.TrimEnd('/') + "/" + path.TrimStart('/'));
    }

    /// <summary>Height from a path such as <c>…/720/index.m3u8</c> or <c>…_1080p.mp4</c>.</summary>
    public static int? GuessHeight(Uri url)
    {
        var match = HeightInPath().Matches(url.AbsolutePath).LastOrDefault();
        return match is null ? null : int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    /// <summary>Unix seconds → time; null when unparsable or implausible.</summary>
    public static DateTimeOffset? FromUnixSeconds(string? value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds is >= 1_000_000_000 and <= 9_999_999_999
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;

    public static string? QueryParameter(Uri url, string name)
    {
        foreach (var part in url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var key = eq < 0 ? part : part[..eq];
            if (string.Equals(Uri.UnescapeDataString(key), name, StringComparison.Ordinal))
                return eq < 0 ? string.Empty : Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return null;
    }

    private static string Invariant(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
}
