using System.Globalization;
using System.Text.RegularExpressions;
using Reelay.Providers.Abstractions;

namespace Reelay.Extensions.Streams;

/// <summary>A variant (<c>#EXT-X-STREAM-INF</c>) of an HLS master playlist.</summary>
internal sealed record HlsVariant(Uri Url, int? Bandwidth, int? Width, int? Height, string? Codecs);

/// <summary>An alternative rendition (<c>#EXT-X-MEDIA</c>): audio, subtitles…</summary>
internal sealed record HlsRendition(string Type, string? Language, string? Name, Uri? Url, bool IsDefault);

/// <summary>Minimal HLS playlist reader: enough to tell master from media playlists and read variant heights.</summary>
internal sealed partial class HlsPlaylist
{
    [GeneratedRegex("""([A-Z0-9-]+)=("[^"]*"|[^,]*)""", RegexOptions.CultureInvariant)]
    private static partial Regex AttributePattern();

    public bool IsValid { get; private init; }
    public bool IsMaster => Variants.Count > 0;
    public IReadOnlyList<HlsVariant> Variants { get; private init; } = [];
    public IReadOnlyList<HlsRendition> Renditions { get; private init; } = [];

    /// <summary>Segment URLs of a media playlist.</summary>
    public IReadOnlyList<Uri> Segments { get; private init; } = [];

    /// <summary>Highest variant height, or null when no variant declares a resolution.</summary>
    public int? MaxHeight => Variants.Select(v => v.Height).Where(h => h is > 0).DefaultIfEmpty(null).Max();

    /// <summary>Subtitle renditions of a master playlist; format <c>m3u8</c> = a WebVTT segment playlist.</summary>
    public IReadOnlyList<SubtitleTrack> SubtitleTracks() =>
        Renditions
            .Where(r => r.Type.Equals("SUBTITLES", StringComparison.OrdinalIgnoreCase) && r.Url is not null)
            .Select(r => new SubtitleTrack(LanguageCodes.Normalize(r.Language ?? r.Name), r.Name ?? r.Language ?? "unknown", r.Url!, "m3u8"))
            .ToList();

    public static HlsPlaylist Parse(string text, Uri baseUrl)
    {
        var lines = text.Replace("\r", string.Empty).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Count == 0 || !lines[0].TrimStart('\uFEFF').StartsWith("#EXTM3U", StringComparison.Ordinal))
            return new HlsPlaylist();

        var variants = new List<HlsVariant>();
        var renditions = new List<HlsRendition>();
        var segments = new List<Uri>();
        Dictionary<string, string>? pendingVariant = null;
        foreach (var line in lines)
        {
            if (line.StartsWith(StreamInfTag, StringComparison.Ordinal))
                pendingVariant = ParseAttributes(line[StreamInfTag.Length..]);
            else if (line.StartsWith(MediaTag, StringComparison.Ordinal))
                renditions.Add(ToRendition(ParseAttributes(line[MediaTag.Length..]), baseUrl));
            else if (!line.StartsWith('#') && Resolve(baseUrl, line) is { } url)
            {
                // A URI line belongs to the #EXT-X-STREAM-INF right above it; any other is a segment.
                if (pendingVariant is not null)
                    variants.Add(ToVariant(pendingVariant, url));
                else
                    segments.Add(url);
                pendingVariant = null;
            }
        }

        return new HlsPlaylist { IsValid = true, Variants = variants, Renditions = renditions, Segments = segments };
    }

    private const string StreamInfTag = "#EXT-X-STREAM-INF:";
    private const string MediaTag = "#EXT-X-MEDIA:";

    private static HlsRendition ToRendition(Dictionary<string, string> a, Uri baseUrl) =>
        new(a.GetValueOrDefault("TYPE", string.Empty),
            a.GetValueOrDefault("LANGUAGE"),
            a.GetValueOrDefault("NAME"),
            a.TryGetValue("URI", out var uri) ? Resolve(baseUrl, uri) : null,
            string.Equals(a.GetValueOrDefault("DEFAULT"), "YES", StringComparison.OrdinalIgnoreCase));

    private static HlsVariant ToVariant(Dictionary<string, string> a, Uri url)
    {
        var (width, height) = ParseResolution(a.GetValueOrDefault("RESOLUTION"));
        return new HlsVariant(url, ParseInt(a.GetValueOrDefault("BANDWIDTH")), width, height, a.GetValueOrDefault("CODECS"));
    }

    private static (int? Width, int? Height) ParseResolution(string? resolution)
    {
        var parts = resolution?.Split('x', 'X');
        return parts is { Length: 2 } ? (ParseInt(parts[0]), ParseInt(parts[1])) : (null, null);
    }

    private static int? ParseInt(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static Dictionary<string, string> ParseAttributes(string list)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in AttributePattern().Matches(list))
            result[m.Groups[1].Value] = m.Groups[2].Value.Trim('"');
        return result;
    }

    private static Uri? Resolve(Uri baseUrl, string reference) =>
        Uri.TryCreate(baseUrl, reference, out var uri) ? uri : null;
}
