using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Core.Infrastructure;
using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Integrations.Arr;
using Reelay.Integrations.Http;
using Reelay.Providers.Abstractions;

namespace Reelay.Integrations.Library;

/// <summary>
/// What the library already has of a title: Radarr/Sonarr's file records, then the video files in the title's
/// Radarr/Sonarr folder and in Reelay's own folder (files Radarr/Sonarr don't track would be overwritten too).
/// </summary>
public sealed class LibraryInventory(
    IRadarrClient radarr,
    ISonarrClient sonarr,
    IOptionsMonitor<LibraryOptions> libraryOptions,
    IOptionsMonitor<ImportOptions> importOptions,
    ILogger<LibraryInventory> logger) : ILibraryInventory
{
    private static readonly LibraryItem MovieItem = new(0, 0);

    public async Task<IReadOnlyDictionary<LibraryItem, string>> FindExistingAsync(
        MediaKind kind, int tmdbId, string title, int? year, CancellationToken cancellationToken)
    {
        var paths = new MediaPaths(libraryOptions.CurrentValue);
        var found = new Dictionary<LibraryItem, string>();
        var arrFolder = await TryAddFromArrAsync(kind, tmdbId, found, cancellationToken);
        var ownFolder = kind == MediaKind.Movie ? paths.MovieFolder(title, year, tmdbId) : paths.ShowFolder(title, year, tmdbId);

        foreach (var folder in new[] { arrFolder, ownFolder }.OfType<string>().Distinct())
            AddFromDisk(kind, folder, found);
        return found;
    }

    /// <summary>Adds the files Radarr/Sonarr know; returns the title's folder (local path) when they have it.</summary>
    private async Task<string?> TryAddFromArrAsync(MediaKind kind, int tmdbId, Dictionary<LibraryItem, string> found, CancellationToken ct)
    {
        IArrClient arr = kind == MediaKind.Movie ? radarr : sonarr;
        if (!arr.IsConfigured)
            return null;
        try
        {
            return kind == MediaKind.Movie
                ? await AddFromRadarrAsync(tmdbId, found, ct)
                : await AddFromSonarrAsync(tmdbId, found, ct);
        }
        catch (Exception ex) when (ex.IsNotCancelledBy(ct))
        {
            logger.LogWarning("Could not ask {Manager} what it has of TMDB {TmdbId}: {Reason}", arr.Name, tmdbId, IntegrationHttp.Describe(ex));
            return null;
        }
    }

    private async Task<string?> AddFromRadarrAsync(int tmdbId, Dictionary<LibraryItem, string> found, CancellationToken ct)
    {
        if (await radarr.GetMovieAsync(tmdbId, ct) is not { } movie)
            return null;
        if (movie.FilePath is { } file)
            found[MovieItem] = ToLocal(file) ?? file;
        return ToLocal(movie.Path);
    }

    private async Task<string?> AddFromSonarrAsync(int tmdbId, Dictionary<LibraryItem, string> found, CancellationToken ct)
    {
        if (await sonarr.GetSeriesAsync(tmdbId, null, ct) is not { } series)
            return null;
        foreach (var episode in await sonarr.GetEpisodesAsync(series.Id, ct))
        {
            if (episode.FileId is { } fileId)
                found[new LibraryItem(episode.Season, episode.Episode)] = ToLocal(episode.FilePath) ?? episode.FilePath ?? $"Sonarr episode file {fileId}";
        }
        return ToLocal(series.Path);
    }

    private static void AddFromDisk(MediaKind kind, string folder, Dictionary<LibraryItem, string> found)
    {
        if (kind == MediaKind.Movie)
        {
            if (MediaPaths.FindVideo(folder) is { } video)
                found.TryAdd(MovieItem, video);
            return;
        }

        foreach (var (item, video) in MediaPaths.FindEpisodeVideos(folder))
            found.TryAdd(item, video);
    }

    private string? ToLocal(string? arrPath) =>
        PathMapper.ToLocal(arrPath, libraryOptions.CurrentValue.RootPath, importOptions.CurrentValue.ArrRootPath);
}
