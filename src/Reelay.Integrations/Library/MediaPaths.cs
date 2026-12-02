using System.Text.RegularExpressions;
using Reelay.Core.Options;

namespace Reelay.Integrations.Library;

/// <summary>Jellyfin-style library layout, from the current <see cref="LibraryOptions"/>.</summary>
public sealed class MediaPaths(LibraryOptions options)
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".avi", ".ts", ".webm", ".mov",
    };

    public string RootPath => options.RootPath;
    public string MoviesRoot => Resolve(options.MoviesFolder);
    public string ShowsRoot => Resolve(options.ShowsFolder);
    public string ImportRoot => Resolve(options.ImportFolder);

    /// <summary>"Dune - Part Two (2024)".</summary>
    public static string WithYear(string title, int? year)
    {
        var name = FileNames.Sanitize(title);
        return year is > 0 ? $"{name} ({year})" : name;
    }

    /// <summary>movies/Dune (2021) [tmdbid-438631].</summary>
    public string MovieFolder(string title, int? year, int tmdbId) =>
        Path.Combine(MoviesRoot, WithTmdbId(WithYear(title, year), tmdbId));

    /// <summary>shows/Silo (2023) [tmdbid-125988].</summary>
    public string ShowFolder(string title, int? year, int tmdbId) =>
        Path.Combine(ShowsRoot, WithTmdbId(WithYear(title, year), tmdbId));

    /// <summary>"Dune (2021)" — file name without extension.</summary>
    public static string MovieFileName(string title, int? year) => WithYear(title, year);

    /// <summary>"Silo S01E02" — file name without extension.</summary>
    public static string EpisodeFileName(string showTitle, int season, int episode) =>
        $"{FileNames.Sanitize(showTitle)} S{season:D2}E{episode:D2}";

    public static string SeasonFolderName(int season) => $"Season {season:D2}";

    /// <summary>An existing "Season 1"/"Season 01"/"Specials" folder of the show, or "Season NN" to be created.</summary>
    public static string FindOrNameSeasonFolder(string showFolder, int season)
    {
        if (Directory.Exists(showFolder))
        {
            var pattern = season == 0 ? @"^(Season\s*0+|Specials)$" : $@"^Season\s*0*{season}$";
            var existing = Directory.EnumerateDirectories(showFolder)
                .FirstOrDefault(d => Regex.IsMatch(Path.GetFileName(d), pattern, RegexOptions.IgnoreCase));
            if (existing is not null)
                return existing;
        }

        return Path.Combine(showFolder, SeasonFolderName(season));
    }

    /// <summary>"name.en.srt" next to the video.</summary>
    public static string SidecarPath(string folder, string videoBaseName, string suffix) =>
        Path.Combine(folder, videoBaseName + suffix + ".srt");

    public static bool IsVideo(string path) => VideoExtensions.Contains(Path.GetExtension(path));

    public static string? FindVideo(string folder) =>
        Directory.Exists(folder) ? Directory.EnumerateFiles(folder).Where(IsVideo).OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault() : null;

    /// <summary>Matches our names, release names and Sonarr renames; "(?!\d)" keeps E01 from matching E010.</summary>
    public static string? FindEpisodeVideo(string showFolder, int season, int episode)
    {
        if (!Directory.Exists(showFolder))
            return null;
        var tag = new Regex($@"S0*{season}(?:E\d+)*E0*{episode}(?!\d)", RegexOptions.IgnoreCase);
        return Directory.EnumerateFiles(showFolder, "*", SearchOption.AllDirectories)
            .FirstOrDefault(f => IsVideo(f) && tag.IsMatch(Path.GetFileName(f)));
    }

    /// <summary>Relative folders hang below the library root; absolute ones are used as they are.</summary>
    public string Resolve(string folder) => Path.Combine(options.RootPath, folder);

    private string WithTmdbId(string name, int tmdbId) =>
        options.IncludeTmdbIdInFolderName && tmdbId > 0 ? $"{name} [tmdbid-{tmdbId}]" : name;
}
