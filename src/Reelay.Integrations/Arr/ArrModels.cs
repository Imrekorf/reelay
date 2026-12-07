namespace Reelay.Integrations.Arr;

/// <summary>What Radarr/Sonarr need to add a title that isn't in their library yet.</summary>
/// <param name="RootFolderPath">Root folder as Radarr/Sonarr see it; added to them when missing.</param>
/// <param name="TvdbId">Sonarr: TVDB id from TMDB's external ids, if known (more reliable lookup).</param>
/// <param name="FolderName">Folder below the root ("Silo (2023) [tmdbid-125988]"); null = Radarr/Sonarr name it.</param>
public sealed record ArrAddRequest(
    int TmdbId,
    string Title,
    string RootFolderPath,
    int QualityProfileId,
    bool Monitored,
    int? TvdbId = null,
    string? FolderName = null);

/// <summary>A movie in Radarr or a series in Sonarr.</summary>
/// <param name="Path">Folder as Radarr/Sonarr see it.</param>
/// <param name="FilePath">Radarr: path of the movie file, if it has one.</param>
/// <param name="FileId">Radarr: id of the movie file, if it has one.</param>
public sealed record ArrTitle(int Id, int TmdbId, string Path, string? FilePath = null, int? FileId = null);

/// <summary>A Sonarr episode, with its file when it has one.</summary>
public sealed record ArrEpisode(int Id, int Season, int Episode, int? FileId, string? FilePath);

/// <summary>A command (<c>api/v3/command</c>).</summary>
public sealed record ArrCommand(int Id, string Status, string? Message)
{
    private static readonly string[] Finished = ["completed", "failed", "aborted", "cancelled", "orphaned"];

    public bool IsFinished => Finished.Contains(Status, StringComparer.OrdinalIgnoreCase);
    public bool IsFailed => IsFinished && !Status.Equals("completed", StringComparison.OrdinalIgnoreCase);
}
