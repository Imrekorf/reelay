using System.Text;
using Reelay.Core.Services;

namespace Reelay.Integrations.Library;

/// <summary>
/// Scene-style release names ("The.Gilded.Age.S01E05.1080p.WEB-DL.AAC.H.264-Reelay") from what ffprobe
/// reports. Radarr/Sonarr parse quality and release group from them; Bazarr uses them to match subtitles.
/// </summary>
public static class ReleaseName
{
    /// <summary>Embed providers are web sources.</summary>
    private const string Source = "WEB-DL";

    /// <summary>Shows leave out the year like scene releases; Sonarr matches on the title.</summary>
    public static string ForEpisode(string showTitle, int season, int episode, MediaFileInfo info, string? group) =>
        Join(SceneTitle(showTitle), $"S{season:D2}E{episode:D2}", info, group);

    public static string ForMovie(string title, int? year, MediaFileInfo info, string? group) =>
        Join(year is > 0 ? $"{SceneTitle(title)}.{year}" : SceneTitle(title), null, info, group);

    private static string Join(string title, string? episodeTag, MediaFileInfo info, string? group)
    {
        var parts = new List<string> { title };
        if (episodeTag is not null)
            parts.Add(episodeTag);
        parts.Add(Resolution(info.Width, info.Height));
        parts.Add(Source);
        if (Audio(info.AudioCodec) is { } audio)
            parts.Add(audio);
        if (Video(info.VideoCodec) is { } video)
            parts.Add(video);

        var name = string.Join('.', parts);
        var safeGroup = new string((group ?? string.Empty).Where(char.IsAsciiLetterOrDigit).ToArray());
        return safeGroup.Length > 0 ? $"{name}-{safeGroup}" : name;
    }

    /// <summary>"Dune: Part Two" → "Dune.Part.Two", "Grey's Anatomy" → "Greys.Anatomy", "Tom &amp; Jerry" → "Tom.and.Jerry".</summary>
    internal static string SceneTitle(string title)
    {
        var sb = new StringBuilder(title.Length);
        foreach (var c in FileNames.Sanitize(title))
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(c);
            else if (c is '&')
                sb.Append(".and.");
            else if (c is not ('\'' or '’'))
                sb.Append('.');
        }

        var parts = sb.ToString().Split('.', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? string.Join('.', parts) : "Unknown";
    }

    /// <summary>Width counts too: a cropped widescreen 1920x800 is still 1080p.</summary>
    internal static string Resolution(int? width, int? height)
    {
        var w = width ?? 0;
        var h = height ?? 0;
        return w >= 3200 || h >= 1800 ? "2160p"
            : w >= 1700 || h >= 900 ? "1080p"
            : w >= 1100 || h >= 600 ? "720p"
            : "480p";
    }

    private static string? Audio(string? codec) => codec?.ToLowerInvariant() switch
    {
        null or "" => null,
        "aac" => "AAC",
        "eac3" => "DDP",
        "ac3" => "DD",
        "opus" => "Opus",
        "mp3" => "MP3",
        "flac" => "FLAC",
        "truehd" => "TrueHD",
        var other when other.StartsWith("dts") => "DTS",
        var other => other.ToUpperInvariant(),
    };

    private static string? Video(string? codec) => codec?.ToLowerInvariant() switch
    {
        null or "" => null,
        "h264" or "avc" or "avc1" => "H.264",
        "hevc" or "h265" => "H.265",
        "av1" => "AV1",
        "vp9" => "VP9",
        "mpeg2video" => "MPEG2",
        var other => other.ToUpperInvariant(),
    };
}
