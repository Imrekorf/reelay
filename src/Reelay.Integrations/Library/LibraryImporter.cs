using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Core.Entities;
using Reelay.Core.Infrastructure;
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
/// <para>
/// An item the library already has is only replaced when the job allows it; otherwise the result names the
/// existing file and nothing is moved.
/// </para>
/// </summary>
public sealed class LibraryImporter(
    IRadarrClient radarr,
    ISonarrClient sonarr,
    IJellyfinClient jellyfin,
    IBazarrClient bazarr,
    ITmdbClient tmdb,
    ILibraryInventory inventory,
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
        if (Validate(item) is { } invalid)
            return invalid;
        if (!item.Job.ReplaceExisting && await FindExistingAsync(item, cancellationToken) is { } existing)
            return AlreadyInLibrary(existing);

        var work = StartWork(item);
        if (work.Import.Mode == ImportMode.Arr && work.Arr.IsConfigured
            && await TryImportThroughArrAsync(work, cancellationToken) is { } imported)
            return imported;
        return await MoveIntoLibraryAsync(work, cancellationToken);
    }

    private static ImportResult? Validate(ImportItem item)
    {
        if (!File.Exists(item.VideoPath))
            return new ImportResult(false, null, $"The downloaded file {item.VideoPath} does not exist.");
        if (item.Request.Kind == MediaKind.Tv && (item.Job.Season is null || item.Job.Episode is null))
            return new ImportResult(false, null, "An episode job without season/episode number can't be imported.");
        return null;
    }

    private async Task<string?> FindExistingAsync(ImportItem item, CancellationToken ct)
    {
        var request = item.Request;
        var existing = await inventory.FindExistingAsync(request.Kind, request.TmdbId, request.Title, request.Year, ct);
        return existing.GetValueOrDefault(new LibraryItem(item.Job.Season ?? 0, item.Job.Episode ?? 0));
    }

    private static ImportResult AlreadyInLibrary(string existingFile) =>
        new(false, null, $"Already in the library: {existingFile}", existingFile);

    private ImportWork StartWork(ImportItem item)
    {
        var import = importOptions.CurrentValue;
        var releaseGroup = string.IsNullOrWhiteSpace(import.ReleaseGroup) ? appOptions.CurrentValue.Name : import.ReleaseGroup;
        IArrClient arr = item.Request.Kind == MediaKind.Movie ? radarr : sonarr;
        return new ImportWork(item, arr, libraryOptions.CurrentValue, import, releaseGroup);
    }

    /// <summary>The Arr route; null when the file should be moved into the library directly instead.</summary>
    private async Task<ImportResult?> TryImportThroughArrAsync(ImportWork work, CancellationToken ct)
    {
        if (!work.IsMovie)
            work.TvdbId = await GetTvdbIdAsync(work.Request.TmdbId, ct);

        work.ArrTitle = await EnsureInArrAsync(work, ct);
        if (work.ArrTitle is null)
        {
            logger.LogWarning("{Manager} does not have \"{Title}\"; moving it into the library directly.", work.Arr.Name, work.Label);
            return null;
        }

        if (!TryMoveToImportFolder(work))
            return null;

        if (!await TryArrImportAsync(work, ct))
        {
            logger.LogWarning("{Manager} did not import \"{Title}\"; moving it into the library directly. " +
                              "{Manager}'s Activity/logs show why it was rejected.", work.Arr.Name, work.Label, work.Arr.Name);
            return null;
        }

        var placed = await LocatePlacedAsync(work, ct);
        if (placed is not null)
            MoveSidecars(work, Path.GetDirectoryName(placed)!, Path.GetFileNameWithoutExtension(placed));
        else if (work.Sidecars.Any(s => File.Exists(s.Path)))
            logger.LogWarning("The subtitles of \"{Title}\" stay in {Folder}: the imported file could not be located.", work.Label, work.ImportFolder);

        FileMover.TryDeleteEmptyFolder(work.ImportFolder);
        logger.LogInformation("{Manager} imported \"{Title}\" as {Release}{Where}.",
            work.Arr.Name, work.Label, work.Release, placed is null ? "" : $" → {placed}");

        await AfterImportAsync(work, placed, ct);
        return new ImportResult(true, placed, $"Imported by {work.Arr.Name} as {work.Release}.");
    }

    /// <summary>Jellyfin naming, inside the Radarr/Sonarr folder when they have the title.</summary>
    private async Task<ImportResult> MoveIntoLibraryAsync(ImportWork work, CancellationToken ct)
    {
        if (work.ArrTitle is null && work.Arr.IsConfigured)
            work.ArrTitle = await TryGetArrTitleAsync(work, ct);

        var arrFolder = work.ToLocal(work.ArrTitle?.Path);
        var (folder, baseName) = LibraryLocation(work, arrFolder);
        var finalPath = Path.Combine(folder, baseName + work.Extension);
        var replace = work.Item.Job.ReplaceExisting;
        if (!replace && File.Exists(finalPath))
            return AlreadyInLibrary(finalPath);
        try
        {
            FileMover.Move(work.Source, finalPath, overwrite: replace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Could not move \"{Title}\" to {Path}; the file stays at {Source}.", work.Label, finalPath, work.Source);
            return new ImportResult(false, null, $"Could not move the file into the library: {ex.Message}");
        }

        MoveSidecars(work, folder, baseName);
        FileMover.TryDeleteEmptyFolder(work.ImportFolder);
        logger.LogInformation("Moved \"{Title}\" into the library: {Path}", work.Label, finalPath);

        // Radarr/Sonarr only see a file put into their folder after a rescan (Bazarr needs them to know it).
        if (work.ArrTitle is not null)
            await RescanArrAsync(work, ct);

        await AfterImportAsync(work, finalPath, ct);
        return new ImportResult(true, finalPath, arrFolder is null ? "Moved into the library." : $"Moved into the {work.Arr.Name} folder.");
    }

    private static (string Folder, string BaseName) LibraryLocation(ImportWork work, string? arrFolder)
    {
        var request = work.Request;
        if (work.IsMovie)
            return (arrFolder ?? work.Paths.MovieFolder(request.Title, request.Year, request.TmdbId),
                MediaPaths.MovieFileName(request.Title, request.Year));

        var showFolder = arrFolder ?? work.Paths.ShowFolder(request.Title, request.Year, request.TmdbId);
        return (MediaPaths.FindOrNameSeasonFolder(showFolder, work.Season),
            MediaPaths.EpisodeFileName(request.Title, work.Season, work.Episode));
    }

    private async Task<ArrTitle?> EnsureInArrAsync(ImportWork work, CancellationToken ct)
    {
        await AddLock.WaitAsync(ct);
        try
        {
            var existing = await GetArrTitleAsync(work, ct);
            return existing is not null || !work.Import.AddMissingTitles ? existing : await AddToArrAsync(work, ct);
        }
        catch (Exception ex) when (ex.IsNotCancelledBy(ct))
        {
            logger.LogWarning("Could not look up/add \"{Title}\" in {Manager}: {Reason}", work.Request.Title, work.Arr.Name, IntegrationHttp.Describe(ex));
            return null;
        }
        finally
        {
            AddLock.Release();
        }
    }

    private async Task<ArrTitle?> AddToArrAsync(ImportWork work, CancellationToken ct)
    {
        var (arr, request) = (work.Arr, work.Request);
        var rootFolder = !string.IsNullOrWhiteSpace(arr.RootFolderPath)
            ? arr.RootFolderPath
            : PathMapper.ToRemoteBelowRoot(work.IsMovie ? work.Paths.MoviesRoot : work.Paths.ShowsRoot, work.Paths.RootPath, work.Import.ArrRootPath);
        if (rootFolder is null)
        {
            logger.LogWarning("Can't work out {Manager}'s root folder for \"{Title}\": the {Kind} folder is outside the library. " +
                              "Set {Manager}:RootFolderPath.", arr.Name, request.Title, work.IsMovie ? "movies" : "shows", arr.Name);
            return null;
        }

        var folderName = work.Paths.TitleFolderName(request.Title, request.Year, request.TmdbId);
        var add = new ArrAddRequest(request.TmdbId, request.Title, rootFolder, arr.QualityProfileId, arr.Monitored, work.TvdbId, folderName);
        var added = work.IsMovie ? await radarr.AddMovieAsync(add, ct) : await sonarr.AddSeriesAsync(add, ct);
        if (added is null)
            logger.LogWarning("{Manager} can't find TMDB {TmdbId} (\"{Title}\") to add it.", arr.Name, request.TmdbId, request.Title);
        else
            logger.LogInformation("Added \"{Title}\" to {Manager} ({Path}).", request.Title, arr.Name, added.Path);
        return added;
    }

    private Task<ArrTitle?> GetArrTitleAsync(ImportWork work, CancellationToken ct) =>
        work.IsMovie ? radarr.GetMovieAsync(work.Request.TmdbId, ct) : sonarr.GetSeriesAsync(work.Request.TmdbId, work.TvdbId, ct);

    private async Task<ArrTitle?> TryGetArrTitleAsync(ImportWork work, CancellationToken ct)
    {
        try
        {
            return await GetArrTitleAsync(work, ct);
        }
        catch (Exception ex) when (ex.IsNotCancelledBy(ct))
        {
            logger.LogDebug("Could not look up TMDB {TmdbId} in {Manager}: {Reason}", work.Request.TmdbId, work.Arr.Name, IntegrationHttp.Describe(ex));
            return null;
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
        catch (Exception ex) when (ex.IsNotCancelledBy(ct))
        {
            logger.LogDebug("No TVDB id for TMDB {TmdbId}: {Reason}", tmdbId, IntegrationHttp.Describe(ex));
            return null;
        }
    }

    /// <summary>Moves the video and subtitles into a release-named import folder; false when it can't be used (permissions).</summary>
    private bool TryMoveToImportFolder(ImportWork work)
    {
        var folder = Path.Combine(work.Paths.ImportRoot, work.Release);
        var target = Path.Combine(folder, work.Release + work.Extension);
        try
        {
            FileMover.Move(work.Source, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not use the import folder {Folder} ({Reason}); moving the file into the library directly.", folder, ex.Message);
            return false;
        }

        work.Source = target;
        work.ImportFolder = folder;
        MoveSidecars(work, folder, work.Release);
        return true;
    }

    /// <summary>True when Radarr/Sonarr took the file out of the import folder.</summary>
    private async Task<bool> TryArrImportAsync(ImportWork work, CancellationToken ct)
    {
        var arr = work.Arr;
        var arrFolder = PathMapper.ToRemote(work.ImportFolder!, work.Library.RootPath, work.Import.ArrRootPath);
        try
        {
            var started = await arr.ImportFolderAsync(arrFolder, ct);
            logger.LogInformation("Asked {Manager} to import \"{Title}\" from {Folder}.", arr.Name, work.Label, arrFolder);

            var command = await WaitForCommandAsync(arr, started, TimeSpan.FromMinutes(Math.Max(1, work.Import.TimeoutMinutes)), ct);
            if (!command.IsFinished)
                logger.LogWarning("{Manager} did not finish importing \"{Title}\" within {Minutes} min.", arr.Name, work.Label, work.Import.TimeoutMinutes);
            else if (command.IsFailed)
                logger.LogWarning("{Manager}'s import of \"{Title}\" ended as {Status}: {Message}", arr.Name, work.Label, command.Status, command.Message);
        }
        catch (Exception ex) when (ex.IsNotCancelledBy(ct))
        {
            logger.LogWarning("Could not hand \"{Title}\" to {Manager}: {Reason}", work.Label, arr.Name, IntegrationHttp.Describe(ex));
        }

        return !File.Exists(work.Source);
    }

    private async Task RescanArrAsync(ImportWork work, CancellationToken ct)
    {
        try
        {
            await WaitForCommandAsync(work.Arr, await work.Arr.RescanAsync(work.ArrTitle!.Id, ct), RescanWait, ct);
        }
        catch (Exception ex) when (ex.IsNotCancelledBy(ct))
        {
            logger.LogWarning("Could not ask {Manager} to rescan \"{Title}\": {Reason}", work.Arr.Name, work.Label, IntegrationHttp.Describe(ex));
        }
    }

    /// <summary>Polls until the command finishes, is no longer known, or <paramref name="timeout"/> passes; returns its last state.</summary>
    private async Task<ArrCommand> WaitForCommandAsync(IArrClient arr, ArrCommand command, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!command.IsFinished && DateTime.UtcNow < deadline)
        {
            await Task.Delay(PollInterval, ct);
            if (await arr.GetCommandAsync(command.Id, ct) is not { } current)
                break;
            command = current;
        }
        return command;
    }

    /// <summary>Where Radarr/Sonarr put the file: their file record first, then a search of the title's folder.</summary>
    private async Task<string?> LocatePlacedAsync(ImportWork work, CancellationToken ct)
    {
        try
        {
            return work.IsMovie ? await LocatePlacedMovieAsync(work, ct) : await LocatePlacedEpisodeAsync(work, ct);
        }
        catch (Exception ex) when (ex.IsNotCancelledBy(ct))
        {
            logger.LogDebug("Could not locate the imported file of \"{Title}\": {Reason}", work.Request.Title, IntegrationHttp.Describe(ex));
            return null;
        }
    }

    private async Task<string?> LocatePlacedMovieAsync(ImportWork work, CancellationToken ct)
    {
        var movie = await radarr.GetMovieAsync(work.Request.TmdbId, ct) ?? work.ArrTitle!;
        if (work.ToLocal(movie.FilePath) is { } file && File.Exists(file))
            return file;
        return work.ToLocal(movie.Path) is { } folder ? MediaPaths.FindVideo(folder) : null;
    }

    private async Task<string?> LocatePlacedEpisodeAsync(ImportWork work, CancellationToken ct)
    {
        var episode = await sonarr.GetEpisodeAsync(work.ArrTitle!.Id, work.Season, work.Episode, ct);
        if (work.ToLocal(episode?.FilePath) is { } file && File.Exists(file))
            return file;
        return work.ToLocal(work.ArrTitle.Path) is { } showFolder ? MediaPaths.FindEpisodeVideo(showFolder, work.Season, work.Episode) : null;
    }

    /// <summary>Jellyfin and Bazarr; never fails the import.</summary>
    private async Task AfterImportAsync(ImportWork work, string? videoPath, CancellationToken ct)
    {
        if (work.Import.NotifyJellyfin && jellyfin.IsConfigured && videoPath is not null)
            await jellyfin.NotifyChangedAsync([videoPath, .. work.Sidecars.Where(s => File.Exists(s.Path)).Select(s => s.Path)], ct);

        if (work.Import.TriggerBazarr && bazarr.IsConfigured && work.ArrTitle is not null)
            await RequestSubtitlesAsync(work, ct);
    }

    private async Task RequestSubtitlesAsync(ImportWork work, CancellationToken ct)
    {
        try
        {
            if (work.IsMovie)
            {
                var movie = await radarr.GetMovieAsync(work.Request.TmdbId, ct) ?? work.ArrTitle!;
                await bazarr.SearchMovieAsync(movie.Id, movie.FileId, ct);
            }
            else if (await sonarr.GetEpisodeAsync(work.ArrTitle!.Id, work.Season, work.Episode, ct) is { } episode)
            {
                await bazarr.SearchEpisodeAsync(work.ArrTitle.Id, episode.Id, episode.FileId, ct);
            }
        }
        catch (Exception ex) when (ex.IsNotCancelledBy(ct))
        {
            logger.LogWarning("Could not ask Bazarr for subtitles of \"{Title}\": {Reason}", work.Request.Title, IntegrationHttp.Describe(ex));
        }
    }

    /// <summary>Moves the subtitles that still exist next to the video as "{baseName}.en.srt"; failures are only logged.</summary>
    private void MoveSidecars(ImportWork work, string folder, string baseName)
    {
        foreach (var sidecar in work.Sidecars.Where(s => File.Exists(s.Path)))
        {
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

    /// <summary>One import: its fixed inputs, plus where the file is now and what Radarr/Sonarr know about the title.</summary>
    private sealed class ImportWork(ImportItem item, IArrClient arr, LibraryOptions library, ImportOptions import, string releaseGroup)
    {
        public ImportItem Item { get; } = item;
        public IArrClient Arr { get; } = arr;
        public LibraryOptions Library { get; } = library;
        public ImportOptions Import { get; } = import;
        public MediaPaths Paths { get; } = new(library);
        public IReadOnlyList<Sidecar> Sidecars { get; } = Sidecar.From(item.Subtitles);
        public string Extension { get; } = Path.GetExtension(item.VideoPath);

        public MediaRequest Request => Item.Request;
        public bool IsMovie => Request.Kind == MediaKind.Movie;
        public int Season => Item.Job.Season ?? 0;
        public int Episode => Item.Job.Episode ?? 0;
        public string Label => IsMovie ? $"{Request.Title} ({Request.Year})" : $"{Request.Title} S{Season:D2}E{Episode:D2}";

        public string Release => IsMovie
            ? ReleaseName.ForMovie(Request.Title, Request.Year, Item.Info, releaseGroup)
            : ReleaseName.ForEpisode(Request.Title, Season, Episode, Item.Info, releaseGroup);

        public string Source { get; set; } = item.VideoPath;
        public string? ImportFolder { get; set; }
        public ArrTitle? ArrTitle { get; set; }
        public int? TvdbId { get; set; }

        public string? ToLocal(string? arrPath) => PathMapper.ToLocal(arrPath, Library.RootPath, Import.ArrRootPath);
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
                var language = LanguageCodes.ToIsoCode(subtitle.Language)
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
