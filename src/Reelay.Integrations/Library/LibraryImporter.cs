using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Integrations.Arr;
using Reelay.Integrations.Bazarr;
using Reelay.Integrations.Http;
using Reelay.Integrations.Jellyfin;
using Reelay.Integrations.Tmdb;
using Reelay.Providers.Abstractions;

namespace Reelay.Integrations.Library;

/// <summary>
/// Puts a finished, validated download into the library.
/// <para>
/// <b>Arr</b> (default): make sure Radarr/Sonarr have the title (added unmonitored when missing), move the file
/// with a scene release name into <c>Library:ImportFolder</c>, run DownloadedMoviesScan/DownloadedEpisodesScan
/// (importMode Move) and wait. Radarr/Sonarr report "completed" even when they rejected the file, so the test
/// is whether the file left the import folder. Subtitles follow the video to wherever it was placed.
/// </para>
/// <para>
/// <b>Direct</b> (and the fallback when Arr is off, unavailable or rejects): move into the movies/shows folder
/// with Jellyfin naming, reusing the Radarr/Sonarr folder when they have the title (no duplicate folders).
/// </para>
/// Then, best effort: Jellyfin is told about the file and Bazarr asked to search subtitles.
/// </summary>
public sealed class LibraryImporter(
    IRadarrClient radarr,
    ISonarrClient sonarr,
    IJellyfinClient jellyfin,
    IBazarrClient bazarr,
    ITmdbClient tmdb,
    IOptionsMonitor<LibraryOptions> libraryOptions,
    IOptionsMonitor<ImportOptions> importOptions,
    IOptionsMonitor<AppOptions> appOptions,
    ILogger<LibraryImporter> logger) : ILibraryImporter
{
    // Episodes of one show finishing together must not all add the same series.
    private static readonly SemaphoreSlim AddLock = new(1, 1);

    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);
    internal TimeSpan RescanWait { get; init; } = TimeSpan.FromSeconds(60);

    public async Task<ImportResult> ImportAsync(ImportItem item, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        var request = item.Request;
        var isMovie = request.Kind == MediaKind.Movie;
        var library = libraryOptions.CurrentValue;
        var import = importOptions.CurrentValue;
        var paths = new MediaPaths(library);

        if (!File.Exists(item.VideoPath))
            return new ImportResult(false, null, $"The downloaded file {item.VideoPath} does not exist.");
        if (!isMovie && (item.Job.Season is null || item.Job.Episode is null))
            return new ImportResult(false, null, "An episode job without season/episode number can't be imported.");

        var season = item.Job.Season ?? 0;
        var episode = item.Job.Episode ?? 0;
        IArrClient arr = isMovie ? radarr : sonarr;
        var label = isMovie ? $"{request.Title} ({request.Year})" : $"{request.Title} S{season:D2}E{episode:D2}";

        var group = string.IsNullOrWhiteSpace(import.ReleaseGroup) ? appOptions.CurrentValue.Name : import.ReleaseGroup;
        var releaseName = isMovie
            ? ReleaseName.ForMovie(request.Title, request.Year, item.Info, group)
            : ReleaseName.ForEpisode(request.Title, season, episode, item.Info, group);
        var extension = Path.GetExtension(item.VideoPath);
        var sidecars = Sidecar.From(item.Subtitles);

        var source = item.VideoPath;
        string? importFolder = null;
        ArrTitle? arrTitle = null;
        int? tvdbId = null;

        if (import.Mode == ImportMode.Arr && arr.IsConfigured)
        {
            if (!isMovie)
                tvdbId = await GetTvdbIdAsync(request.TmdbId, ct);

            arrTitle = await EnsureInArrAsync(item, isMovie, tvdbId, paths, import, ct);
            if (arrTitle is null)
            {
                logger.LogWarning("{Manager} does not have \"{Title}\"; moving it into the library directly.", arr.Name, label);
            }
            else if (TryMoveToImportFolder(source, paths, releaseName, extension) is { } importPath)
            {
                importFolder = Path.GetDirectoryName(importPath)!;
                source = importPath;
                MoveSidecars(sidecars, importFolder, releaseName);

                if (await TryArrImportAsync(arr, importFolder, importPath, label, library, import, ct))
                {
                    var placed = await LocatePlacedAsync(item, isMovie, arrTitle, paths, library, import, tvdbId, ct);
                    if (placed is not null)
                        MoveSidecars(sidecars, Path.GetDirectoryName(placed)!, Path.GetFileNameWithoutExtension(placed));
                    else if (sidecars.Any(s => File.Exists(s.Path)))
                        logger.LogWarning("The subtitles of \"{Title}\" stay in {Folder}: the imported file could not be located.",
                            label, importFolder);

                    FileMover.TryDeleteEmptyFolder(importFolder);
                    logger.LogInformation("{Manager} imported \"{Title}\" as {Release}{Where}.",
                        arr.Name, label, releaseName, placed is null ? "" : $" → {placed}");

                    await AfterImportAsync(item, isMovie, arrTitle, placed, sidecars, import, ct);
                    return new ImportResult(true, placed, $"Imported by {arr.Name} as {releaseName}.");
                }

                logger.LogWarning("{Manager} did not import \"{Title}\"; moving it into the library directly. " +
                                  "{Manager}'s Activity/logs show why it was rejected.", arr.Name, label, arr.Name);
            }
        }

        // Direct import. Reuse the Radarr/Sonarr folder when they have the title.
        if (arrTitle is null && arr.IsConfigured)
            arrTitle = await TryGetArrTitleAsync(arr, request.TmdbId, isMovie, tvdbId, ct);

        var arrFolder = arrTitle is null ? null : PathMapper.ToLocal(arrTitle.Path, library.RootPath, import.ArrRootPath);
        string folder, baseName;
        if (isMovie)
        {
            folder = arrFolder ?? paths.MovieFolder(request.Title, request.Year, request.TmdbId);
            baseName = MediaPaths.MovieFileName(request.Title, request.Year);
        }
        else
        {
            folder = MediaPaths.FindOrNameSeasonFolder(arrFolder ?? paths.ShowFolder(request.Title, request.Year, request.TmdbId), season);
            baseName = MediaPaths.EpisodeFileName(request.Title, season, episode);
        }

        var finalPath = Path.Combine(folder, baseName + extension);
        try
        {
            FileMover.Move(source, finalPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Could not move \"{Title}\" to {Path}; the file stays at {Source}.", label, finalPath, source);
            return new ImportResult(false, null, $"Could not move the file into the library: {ex.Message}");
        }

        MoveSidecars(sidecars, folder, baseName);
        FileMover.TryDeleteEmptyFolder(importFolder);
        logger.LogInformation("Moved \"{Title}\" into the library: {Path}", label, finalPath);

        // Radarr/Sonarr only see a file put into their folder after a rescan (Bazarr needs them to know it).
        if (arrTitle is not null)
            await RescanArrAsync(arr, arrTitle, label, ct);

        await AfterImportAsync(item, isMovie, arrTitle, finalPath, sidecars, import, ct);
        return new ImportResult(true, finalPath, arrFolder is null ? "Moved into the library." : $"Moved into the {arr.Name} folder.");
    }

    private async Task<ArrTitle?> EnsureInArrAsync(ImportItem item, bool isMovie, int? tvdbId, MediaPaths paths,
        ImportOptions import, CancellationToken ct)
    {
        IArrClient arr = isMovie ? radarr : sonarr;
        var request = item.Request;

        await AddLock.WaitAsync(ct);
        try
        {
            var existing = isMovie
                ? await radarr.GetMovieAsync(request.TmdbId, ct)
                : await sonarr.GetSeriesAsync(request.TmdbId, tvdbId, ct);
            if (existing is not null || !import.AddMissingTitles)
                return existing;

            var rootFolder = !string.IsNullOrWhiteSpace(arr.RootFolderPath)
                ? arr.RootFolderPath
                : PathMapper.ToRemoteBelowRoot(isMovie ? paths.MoviesRoot : paths.ShowsRoot, paths.RootPath, import.ArrRootPath);
            if (rootFolder is null)
            {
                logger.LogWarning("Can't work out {Manager}'s root folder for \"{Title}\": the {Kind} folder is outside the library. " +
                                  "Set {Manager}:RootFolderPath.", arr.Name, request.Title, isMovie ? "movies" : "shows", arr.Name);
                return null;
            }

            var add = new ArrAddRequest(request.TmdbId, request.Title, rootFolder,
                arr.QualityProfileId, arr.Monitored, tvdbId);
            var added = isMovie ? await radarr.AddMovieAsync(add, ct) : await sonarr.AddSeriesAsync(add, ct);
            if (added is null)
                logger.LogWarning("{Manager} can't find TMDB {TmdbId} (\"{Title}\") to add it.", arr.Name, request.TmdbId, request.Title);
            else
                logger.LogInformation("Added \"{Title}\" to {Manager} ({Path}).", request.Title, arr.Name, added.Path);
            return added;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Could not look up/add \"{Title}\" in {Manager}: {Reason}", request.Title, arr.Name, IntegrationHttp.Describe(ex));
            return null;
        }
        finally
        {
            AddLock.Release();
        }
    }

    private async Task<int?> GetTvdbIdAsync(int tmdbId, CancellationToken ct)
    {
        if (!tmdb.IsConfigured)
            return null;
        try
        {
            var tvdb = (await tmdb.GetTvAsync(tmdbId, ct))?.ExternalIds?.TvdbId;
            return tvdb is > 0 ? tvdb : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug("No TVDB id for TMDB {TmdbId}: {Reason}", tmdbId, IntegrationHttp.Describe(ex));
            return null;
        }
    }

    private async Task<ArrTitle?> TryGetArrTitleAsync(IArrClient arr, int tmdbId, bool isMovie, int? tvdbId, CancellationToken ct)
    {
        try
        {
            return isMovie ? await radarr.GetMovieAsync(tmdbId, ct) : await sonarr.GetSeriesAsync(tmdbId, tvdbId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug("Could not look up TMDB {TmdbId} in {Manager}: {Reason}", tmdbId, arr.Name, IntegrationHttp.Describe(ex));
            return null;
        }
    }

    /// <summary>Null when the import folder can't be used (permissions): the file then goes into the library directly.</summary>
    private string? TryMoveToImportFolder(string source, MediaPaths paths, string releaseName, string extension)
    {
        var folder = Path.Combine(paths.ImportRoot, releaseName);
        var target = Path.Combine(folder, releaseName + extension);
        try
        {
            FileMover.Move(source, target);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not use the import folder {Folder} ({Reason}); moving the file into the library directly.",
                folder, ex.Message);
            return null;
        }
    }

    private async Task<bool> TryArrImportAsync(IArrClient arr, string importFolder, string importPath, string label,
        LibraryOptions library, ImportOptions import, CancellationToken ct)
    {
        var arrFolder = PathMapper.ToRemote(importFolder, library.RootPath, import.ArrRootPath);
        try
        {
            var command = await arr.ImportFolderAsync(arrFolder, ct);
            logger.LogInformation("Asked {Manager} to import \"{Title}\" from {Folder}.", arr.Name, label, arrFolder);

            var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(Math.Max(1, import.TimeoutMinutes));
            while (!command.IsFinished)
            {
                if (DateTime.UtcNow > deadline)
                {
                    logger.LogWarning("{Manager} did not finish importing \"{Title}\" within {Minutes} min.", arr.Name, label, import.TimeoutMinutes);
                    break;
                }

                await Task.Delay(PollInterval, ct);
                var current = await arr.GetCommandAsync(command.Id, ct);
                if (current is null)
                    break;
                command = current;
            }

            if (command.IsFailed)
                logger.LogWarning("{Manager}'s import of \"{Title}\" ended as {Status}: {Message}", arr.Name, label, command.Status, command.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Could not hand \"{Title}\" to {Manager}: {Reason}", label, arr.Name, IntegrationHttp.Describe(ex));
        }

        return !File.Exists(importPath);
    }

    /// <summary>Where Radarr/Sonarr put the file: their file record first, then a search of the title's folder.</summary>
    private async Task<string?> LocatePlacedAsync(ImportItem item, bool isMovie, ArrTitle title, MediaPaths paths,
        LibraryOptions library, ImportOptions import, int? tvdbId, CancellationToken ct)
    {
        string? ToLocal(string? p) => PathMapper.ToLocal(p, library.RootPath, import.ArrRootPath);
        try
        {
            if (isMovie)
            {
                var movie = await radarr.GetMovieAsync(item.Request.TmdbId, ct) ?? title;
                if (ToLocal(movie.FilePath) is { } file && File.Exists(file))
                    return file;
                return ToLocal(movie.Path) is { } folder ? MediaPaths.FindVideo(folder) : null;
            }

            var ep = await sonarr.GetEpisodeAsync(title.Id, item.Job.Season!.Value, item.Job.Episode!.Value, ct);
            if (ToLocal(ep?.FilePath) is { } epFile && File.Exists(epFile))
                return epFile;
            return ToLocal(title.Path) is { } showFolder
                ? MediaPaths.FindEpisodeVideo(showFolder, item.Job.Season!.Value, item.Job.Episode!.Value)
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug("Could not locate the imported file of \"{Title}\": {Reason}", item.Request.Title, IntegrationHttp.Describe(ex));
            return null;
        }
    }

    private async Task RescanArrAsync(IArrClient arr, ArrTitle title, string label, CancellationToken ct)
    {
        try
        {
            var command = await arr.RescanAsync(title.Id, ct);
            var deadline = DateTime.UtcNow + RescanWait;
            while (!command.IsFinished && DateTime.UtcNow < deadline)
            {
                await Task.Delay(PollInterval, ct);
                if (await arr.GetCommandAsync(command.Id, ct) is not { } current)
                    break;
                command = current;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Could not ask {Manager} to rescan \"{Title}\": {Reason}", arr.Name, label, IntegrationHttp.Describe(ex));
        }
    }

    /// <summary>Jellyfin and Bazarr; never fails the import.</summary>
    private async Task AfterImportAsync(ImportItem item, bool isMovie, ArrTitle? arrTitle, string? videoPath,
        IReadOnlyList<Sidecar> sidecars, ImportOptions import, CancellationToken ct)
    {
        if (import.NotifyJellyfin && jellyfin.IsConfigured && videoPath is not null)
            await jellyfin.NotifyChangedAsync([videoPath, .. sidecars.Where(s => File.Exists(s.Path)).Select(s => s.Path)], ct);

        if (!import.TriggerBazarr || !bazarr.IsConfigured || arrTitle is null)
            return;

        try
        {
            if (isMovie)
            {
                var movie = await radarr.GetMovieAsync(item.Request.TmdbId, ct) ?? arrTitle;
                await bazarr.SearchMovieAsync(movie.Id, movie.FileId, ct);
            }
            else if (await sonarr.GetEpisodeAsync(arrTitle.Id, item.Job.Season!.Value, item.Job.Episode!.Value, ct) is { } ep)
            {
                await bazarr.SearchEpisodeAsync(arrTitle.Id, ep.Id, ep.FileId, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Could not ask Bazarr for subtitles of \"{Title}\": {Reason}", item.Request.Title, IntegrationHttp.Describe(ex));
        }
    }

    /// <summary>Moves the subtitles that still exist next to the video as "{baseName}.en.srt"; failures are only logged.</summary>
    private void MoveSidecars(IEnumerable<Sidecar> sidecars, string folder, string baseName)
    {
        foreach (var sidecar in sidecars)
        {
            if (!File.Exists(sidecar.Path))
                continue;

            var target = MediaPaths.SidecarPath(folder, baseName, sidecar.Suffix);
            if (string.Equals(Path.GetFullPath(target), Path.GetFullPath(sidecar.Path), StringComparison.Ordinal))
                continue;
            try
            {
                FileMover.Move(sidecar.Path, target);
                sidecar.Path = target;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("Could not move subtitle {Subtitle} to {Target}: {Reason}", sidecar.Path, target, ex.Message);
            }
        }
    }

    /// <summary>A subtitle and the language part of its name (".en", a second English one ".en.2").</summary>
    internal sealed class Sidecar(string path, string suffix)
    {
        public string Path { get; set; } = path;
        public string Suffix { get; } = suffix;

        public static IReadOnlyList<Sidecar> From(IEnumerable<SubtitleFile> subtitles)
        {
            var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var result = new List<Sidecar>();
            foreach (var subtitle in subtitles)
            {
                var language = LanguageCode.Normalize(subtitle.Language)
                               ?? new string((subtitle.Language ?? "").ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
                if (language.Length == 0)
                    language = "und";

                var n = seen[language] = seen.GetValueOrDefault(language) + 1;
                result.Add(new Sidecar(subtitle.Path, n == 1 ? $".{language}" : $".{language}.{n}"));
            }
            return result;
        }
    }
}
