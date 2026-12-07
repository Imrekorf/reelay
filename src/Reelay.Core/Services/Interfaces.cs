using Reelay.Contracts;
using Reelay.Core.Entities;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Services;

// Seams between the parts of the backend. Owner in brackets.

// ---------- providers [engine] ----------

/// <param name="IsPlugin">Runs in the extension host (sandbox); false only for providers registered in DI (tests).</param>
public sealed record RegisteredProvider(IMediaProvider Provider, bool IsPlugin)
{
    public string Key => Provider.Descriptor.Key;
}

/// <summary>All known providers (from the extension host) and their effective state.</summary>
public interface IProviderRegistry
{
    IReadOnlyList<RegisteredProvider> All { get; }
    RegisteredProvider? Get(string key);

    /// <summary>Keys of enabled providers that support <paramref name="kind"/>, in admin priority order.</summary>
    Task<IReadOnlyList<string>> GetEnabledKeysAsync(MediaKind kind, CancellationToken cancellationToken);

    /// <summary>Settings (Providers:{key}:* with descriptor defaults), HTTP client and logger for one call.</summary>
    ProviderContext CreateContext(string key);

    /// <summary>Replaces the extension host's providers. Calls in progress keep their instance.</summary>
    void ReplaceExtensionProviders(IReadOnlyList<IMediaProvider> providers);
}

/// <summary>Whether the engine may fetch from a host a provider returned: it must not be on the local network. [host]</summary>
public interface IPublicNetworkGuard
{
    Task<bool> IsPublicHostAsync(string host, CancellationToken cancellationToken);
}

public sealed record ProviderScore(
    string Key,
    double Score,
    double Reliability,
    double Speed,
    double Availability,
    DateTimeOffset? CooldownUntil,
    ProviderStatsDto Stats)
{
    public bool InCooldown(DateTimeOffset now) => CooldownUntil > now;
}

public interface IProviderScorer
{
    /// <summary>Scores of all providers with history; providers without history get the neutral prior. Cached briefly.</summary>
    Task<IReadOnlyDictionary<string, ProviderScore>> GetScoresAsync(CancellationToken cancellationToken);

    /// <summary>Best provider of <paramref name="keys"/> (cooled-off ones last); null if the list is empty.</summary>
    Task<string?> GetBestAsync(IEnumerable<string> keys, CancellationToken cancellationToken);

    /// <summary>Drop the cache (after new attempts).</summary>
    void Invalidate();
}

/// <summary>Records attempts and maintains ProviderState (consecutive failures, cooldown). Never throws.</summary>
public interface IAttemptRecorder
{
    Task RecordAsync(ProviderAttempt attempt, CancellationToken cancellationToken = default);
}

public interface ISelectionPlanner
{
    /// <summary>Provider keys to try for <paramref name="job"/>, in order. See docs/design.md "SelectionPlanner".</summary>
    Task<IReadOnlyList<string>> PlanAsync(DownloadJob job, IReadOnlySet<string> exclude, CancellationToken cancellationToken);
}

/// <summary>Availability checks and on-demand resolves for search; writes MediaSourceCache.</summary>
public interface ISourceCheckService
{
    Task<IReadOnlyList<SourceAvailabilityDto>> CheckAvailabilityAsync(MediaRef media, IReadOnlyList<string>? providerKeys, CancellationToken cancellationToken);
    Task<IReadOnlyList<SourceAvailabilityDto>> ResolveSourcesAsync(MediaRef media, IReadOnlyList<string>? providerKeys, CancellationToken cancellationToken);

    /// <summary>Cached answers for the media (any provider), for the details view.</summary>
    Task<IReadOnlyList<SourceAvailabilityDto>> GetCachedAsync(MediaKind kind, int tmdbId, CancellationToken cancellationToken);
}

/// <summary>Provider list with scores for the API, enable/disable and settings.</summary>
public interface IProviderCatalog
{
    Task<IReadOnlyList<ProviderDto>> ListAsync(CancellationToken cancellationToken);
    Task<ProviderDto?> GetAsync(string key, CancellationToken cancellationToken);

    /// <summary>Null when the key is unknown.</summary>
    Task<ProviderDto?> UpdateAsync(string key, UpdateProviderDto update, string? user, CancellationToken cancellationToken);
}

// ---------- requests / queue [engine] ----------

public sealed class RequestValidationException(string message) : Exception(message);

public interface IRequestService
{
    /// <summary>Validates, looks up metadata, creates the request and its jobs, wakes the worker.</summary>
    /// <exception cref="RequestValidationException">Unknown provider, no episodes selected, unknown TMDB id…</exception>
    Task<RequestDetailsDto> CreateAsync(CreateRequestDto request, RequestSource source, string? user, CancellationToken cancellationToken);

    Task<PagedResult<RequestSummaryDto>> ListAsync(RequestStatusDto? status, int page, int pageSize, CancellationToken cancellationToken);
    Task<RequestDetailsDto?> GetAsync(Guid id, CancellationToken cancellationToken);
    Task<bool> CancelAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Failed/cancelled jobs back to Pending with a fresh attempt count.</summary>
    Task<bool> RetryAsync(Guid id, CancellationToken cancellationToken);

    Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Answers the jobs waiting for confirmation (all of the request, or only <paramref name="jobId"/>): replace
    /// imports the staged file over the existing one, keep cancels the job and drops the staged file.
    /// </summary>
    Task<bool> ResolveExistingAsync(Guid id, Guid? jobId, bool replace, CancellationToken cancellationToken);
}

/// <summary>Wakes the queue worker (new request, retry). Singleton.</summary>
public interface IQueueSignal
{
    void Notify();
    Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>Live progress not worth a DB write per update (speed, ETA). Singleton.</summary>
public interface IJobProgressTracker
{
    void Report(Guid jobId, DownloadProgress progress);
    DownloadProgress? Get(Guid jobId);
    void Clear(Guid jobId);
}

// ---------- download / validation [engine] ----------

public sealed record DownloadProgress(double Fraction, long? DownloadedBytes, long? TotalBytes, double? BytesPerSecond, TimeSpan? Eta);

public sealed record DownloadSpec(
    ResolvedStream Stream,
    // Folder to write into (created if missing); file name without extension.
    string OutputDirectory,
    string FileNameWithoutExtension);

public enum DownloadFailure { None, Expired, Blocked, Network, NotFound, DiskFull, Cancelled, ToolError }

public sealed record SubtitleFile(string Path, string Language);

public sealed record DownloadResult(
    bool Success,
    string? VideoPath,
    IReadOnlyList<SubtitleFile> Subtitles,
    DownloadFailure Failure,
    // Fraction done when it stopped.
    double Progress,
    long? Bytes,
    TimeSpan Duration,
    string? Detail);

public interface IMediaDownloader
{
    Task<DownloadResult> DownloadAsync(DownloadSpec spec, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken);
}

public sealed record MediaFileInfo(
    TimeSpan Duration,
    int? Width,
    int? Height,
    string? VideoCodec,
    string? AudioCodec,
    IReadOnlyList<string> AudioLanguages,
    long SizeBytes);

public sealed record ValidationResult(bool IsValid, MediaFileInfo? Info, string? Reason);

/// <summary>
/// TMDB runtime a download should match. <paramref name="IsExact"/>: the title's own runtime (movie, episode);
/// false: only the show's typical episode runtime is known.
/// </summary>
public sealed record ExpectedRuntime(int Minutes, bool IsExact);

public interface IMediaValidator
{
    Task<ValidationResult> ValidateAsync(string path, ExpectedRuntime? expected, CancellationToken cancellationToken);
}

// ---------- integrations [integrations] ----------

public interface IMetadataService
{
    /// <summary>Title search (TMDB) or IMDb id ("tt…") lookup; movies and TV.</summary>
    Task<IReadOnlyList<SearchResultDto>> SearchAsync(string query, CancellationToken cancellationToken);

    /// <summary>Details incl. all seasons/episodes; Sources/SubtitleLanguages left empty. Null when unknown.</summary>
    Task<MediaDetailsDto?> GetDetailsAsync(MediaKind kind, int tmdbId, CancellationToken cancellationToken);

    /// <summary>Trending movies and TV of the week (cached briefly).</summary>
    Task<IReadOnlyList<SearchResultDto>> GetTrendingAsync(CancellationToken cancellationToken);

    /// <summary>Popular titles of one kind; <paramref name="page"/> starts at 1.</summary>
    Task<IReadOnlyList<SearchResultDto>> GetPopularAsync(MediaKind kind, int page, CancellationToken cancellationToken);

    Task<IReadOnlyList<GenreDto>> GetGenresAsync(MediaKind kind, CancellationToken cancellationToken);

    /// <summary>Titles of a genre, most popular first; <paramref name="page"/> starts at 1.</summary>
    Task<IReadOnlyList<SearchResultDto>> GetByGenreAsync(MediaKind kind, int genreId, int page, CancellationToken cancellationToken);

    /// <summary>
    /// Titles that have ALL the genres (none = any), in the given order, optionally released between
    /// <paramref name="from"/> and <paramref name="to"/> (inclusive). No filters and popularity descending = the popular list.
    /// </summary>
    Task<IReadOnlyList<SearchResultDto>> GetByGenresAsync(
        MediaKind kind, IReadOnlyList<int> genreIds, DiscoverSortDto sort, DateOnly? from, DateOnly? to, int page, CancellationToken cancellationToken);
}

public sealed record ImportItem(
    MediaRequest Request,
    DownloadJob Job,
    string VideoPath,
    IReadOnlyList<SubtitleFile> Subtitles,
    MediaFileInfo Info,
    string ProviderKey);

/// <param name="ExistingFile">Set when the import stopped because the library already has this item (not replaced).</param>
public sealed record ImportResult(bool Success, string? FinalPath, string? Detail, string? ExistingFile = null);

/// <summary>A movie (season and episode 0) or an episode.</summary>
public readonly record struct LibraryItem(int Season, int Episode);

/// <summary>Files the library already has, so they are not overwritten unasked.</summary>
public interface ILibraryInventory
{
    /// <summary>
    /// Items of the title that already have a file, with its path: Radarr/Sonarr's record and the title's
    /// folders on disk. Best effort: an unreachable Radarr/Sonarr only leaves the disk check.
    /// </summary>
    Task<IReadOnlyDictionary<LibraryItem, string>> FindExistingAsync(MediaKind kind, int tmdbId, string title, int? year, CancellationToken cancellationToken);
}

public interface ILibraryImporter
{
    /// <summary>Moves the file into the library (via Radarr/Sonarr or directly), notifies Jellyfin/Bazarr.</summary>
    Task<ImportResult> ImportAsync(ImportItem item, CancellationToken cancellationToken);
}

/// <summary>Connectivity test for the settings page.</summary>
public sealed record IntegrationStatus(string Name, bool Configured, bool Reachable, string? Detail);

public interface IIntegrationHealth
{
    Task<IReadOnlyList<IntegrationStatus>> CheckAsync(CancellationToken cancellationToken);
}

// ---------- settings [api] ----------

public sealed record SettingDefinition(string Key, string? Description, bool IsSecret);

/// <summary>
/// The only access to the Settings table. Encrypts secret values with ISecretProtector, and reloads the
/// database configuration provider after a change so IOptionsMonitor sees it.
/// </summary>
public interface ISettingsStore
{
    Task<IReadOnlyDictionary<string, string?>> GetOverridesAsync(CancellationToken cancellationToken);
    Task SetAsync(string key, string? value, bool isSecret, string? user, CancellationToken cancellationToken);

    /// <summary>Remove the override; the ini/env/default value applies again.</summary>
    Task ResetAsync(string key, CancellationToken cancellationToken);
}
