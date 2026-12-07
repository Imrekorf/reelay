using System.Text.Json.Serialization;

namespace Reelay.Contracts;

// Enums are serialised as strings (JsonStringEnumConverter on both sides).

[JsonConverter(typeof(JsonStringEnumConverter<MediaKindDto>))]
public enum MediaKindDto { Movie, Tv }

[JsonConverter(typeof(JsonStringEnumConverter<RequestStatusDto>))]
public enum RequestStatusDto { Pending, Active, Completed, PartiallyCompleted, Failed, Cancelled }

[JsonConverter(typeof(JsonStringEnumConverter<JobStatusDto>))]
public enum JobStatusDto { Pending, Resolving, Downloading, Importing, Completed, Failed, Cancelled, NeedsConfirmation }

[JsonConverter(typeof(JsonStringEnumConverter<RequestSourceDto>))]
public enum RequestSourceDto { Web, Api, Seerr }

// ---------- search / media ----------

public sealed record SearchResultDto(
    MediaKindDto Kind,
    int TmdbId,
    string? ImdbId,
    string Title,
    string? Overview,
    DateOnly? ReleaseDate,
    string? PosterUrl,
    double? Rating);

public sealed record GenreDto(int Id, string Name);

/// <summary>Sort order of the browse/filter lists (TMDB discover).</summary>
public enum DiscoverSortDto
{
    PopularityDesc,
    PopularityAsc,
    ReleaseDateDesc,
    ReleaseDateAsc,
    RatingDesc,
    RatingAsc,
    TitleAsc,
    TitleDesc,
}

public sealed record EpisodeDto(int Season, int Episode, string? Title, DateOnly? AirDate, int? RuntimeMinutes, bool Aired);

public sealed record SeasonDto(int Season, string? Name, int EpisodeCount, IReadOnlyList<EpisodeDto> Episodes);

public sealed record SourceAvailabilityDto(
    string ProviderKey,
    string ProviderName,
    // "Available", "NotAvailable", "Unknown"
    string Availability,
    int? Height,
    IReadOnlyList<string> SubtitleLanguages,
    string? Detail,
    DateTimeOffset CheckedAt);

public sealed record MediaDetailsDto(
    MediaKindDto Kind,
    int TmdbId,
    string? ImdbId,
    string Title,
    string? Overview,
    DateOnly? ReleaseDate,
    string? PosterUrl,
    string? BackdropUrl,
    int? RuntimeMinutes,
    IReadOnlyList<string> Genres,
    double? Rating,
    int SeasonCount,
    int EpisodeCount,
    IReadOnlyList<SeasonDto> Seasons,
    IReadOnlyList<SourceAvailabilityDto> Sources,
    // Union of subtitle languages known from <see cref="Sources"/> (cached resolves).
    IReadOnlyList<string> SubtitleLanguages);

// ---------- library (Jellyfin) ----------

[JsonConverter(typeof(JsonStringEnumConverter<LibraryStateDto>))]
public enum LibraryStateDto { NotInLibrary, Partial, Available }

/// <summary>Episodes of one season that Jellyfin has.</summary>
public sealed record LibrarySeasonDto(int Season, IReadOnlyList<int> Episodes);

/// <summary>
/// Whether a title is already in the Jellyfin library. Movies: Available or NotInLibrary. Series: Available when every
/// aired episode is there, Partial when only some are. <see cref="Enabled"/> is false when Jellyfin isn't configured.
/// </summary>
public sealed record LibraryStatusDto(
    bool Enabled,
    LibraryStateDto State,
    int EpisodesInLibrary,
    // Aired episodes (specials excluded) the series has on TMDB; 0 for movies.
    int EpisodesTotal,
    IReadOnlyList<LibrarySeasonDto> Seasons,
    // Link to the title in the Jellyfin web UI; null when it isn't in the library.
    string? PlayUrl = null);

// ---------- requests ----------

/// <summary>Which seasons/episodes to download. Episodes empty = the whole season (aired episodes).</summary>
public sealed record SeasonSelectionDto(int Season, IReadOnlyList<int>? Episodes = null);

public sealed record CreateRequestDto(
    MediaKindDto Kind,
    int TmdbId,
    // TV only; null/empty = all aired episodes of all seasons.
    IReadOnlyList<SeasonSelectionDto>? Seasons = null,
    // null = auto-select.
    string? PreferredProviderKey = null,
    // Restrict auto-select to these providers; null/empty = all enabled.
    IReadOnlyList<string>? AllowedProviderKeys = null,
    // Strict minimum stream height (0 = any quality); null = Selection:MinHeight/AcceptLowerQuality.
    int? MinHeight = null,
    // Download items the library already has and replace their files; false = skip them.
    bool ReplaceExisting = false);

public sealed record AttemptDto(
    long Id,
    string ProviderKey,
    string Stage,
    string Outcome,
    int? Height,
    long DurationMs,
    double? Progress,
    string? Detail,
    DateTimeOffset At,
    // Job (movie/episode) the attempt belongs to; null when the job was deleted.
    Guid? JobId = null);

public sealed record JobDto(
    Guid Id,
    int? Season,
    int? Episode,
    string? EpisodeTitle,
    JobStatusDto Status,
    double Progress,
    // Bytes per second while downloading.
    double? Speed,
    TimeSpan? Eta,
    string? ProviderKey,
    int Attempts,
    int? Height,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    TimeSpan? DownloadDuration,
    long? SizeBytes,
    string? OutputPath);

public sealed record RequestSummaryDto(
    Guid Id,
    MediaKindDto Kind,
    int TmdbId,
    string Title,
    int? Year,
    string? PosterUrl,
    RequestStatusDto Status,
    // Average of the jobs' progress, 0..1.
    double Progress,
    int JobCount,
    int CompletedJobs,
    int FailedJobs,
    string? PreferredProviderKey,
    string? CurrentProviderKey,
    RequestSourceDto Source,
    string? RequestedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    // Strict minimum stream height (0 = any); null = the configured default.
    int? MinHeight = null);

public sealed record RequestDetailsDto(
    RequestSummaryDto Summary,
    IReadOnlyList<string> AllowedProviderKeys,
    IReadOnlyList<JobDto> Jobs,
    // Most recent first.
    IReadOnlyList<AttemptDto> Attempts);

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

// ---------- providers ----------

public sealed record ProviderSettingDto(string Name, string Description, string? Value, string? DefaultValue, bool IsSecret, bool IsOverridden);

public sealed record ProviderStatsDto(
    int Attempts,
    int Successes,
    int Failures,
    int NotAvailable,
    double? MedianResolveMs,
    double? MedianDownloadSeconds,
    double? AverageBytesPerSecond,
    DateTimeOffset? LastSuccessAt,
    DateTimeOffset? LastFailureAt);

public sealed record ProviderDto(
    string Key,
    string DisplayName,
    bool IsEnabled,
    bool SupportsMovies,
    bool SupportsTv,
    // 0..1 credibility score.
    double Score,
    double Reliability,
    double Speed,
    double Availability,
    DateTimeOffset? CooldownUntil,
    bool IsPlugin,
    ProviderStatsDto Stats,
    IReadOnlyList<ProviderSettingDto> Settings);

/// <summary>Null properties are left unchanged. Setting values: null in the dictionary = reset to default.</summary>
public sealed record UpdateProviderDto(bool? IsEnabled = null, IReadOnlyDictionary<string, string?>? Settings = null);

// ---------- extensions ----------

/// <summary>
/// A GitHub repository (https://github.com/owner/repo) or an index.json URL. AccessToken: a GitHub token with
/// read access, for a private repository. KeyId: the key the admin confirmed from the preview; required to add.
/// </summary>
public sealed record AddExtensionRepositoryDto(string Url, string? AccessToken = null, string? KeyId = null);

/// <summary>Null or empty removes the token.</summary>
public sealed record SetAccessTokenDto(string? AccessToken);

/// <summary>What adding the repository would pin: confirm KeyId before adding.</summary>
public sealed record ExtensionRepositoryPreviewDto(string Url, string Name, string KeyId, int ExtensionCount);

public sealed record ExtensionRepositoryDto(
    Guid Id,
    string Url,
    string Name,
    string KeyId,
    bool HasAccessToken,
    long Sequence,
    int ExtensionCount,
    DateTimeOffset? LastFetchedAt,
    string? LastError);

public sealed record ExtensionProviderDto(string Key, string DisplayName, bool SupportsMovies, bool SupportsTv);

/// <summary>An extension a repository offers. NewHosts: hosts the latest version may reach that the installed one may not.</summary>
public sealed record AvailableExtensionDto(
    string Id,
    string Name,
    string Version,
    Guid RepositoryId,
    string RepositoryName,
    IReadOnlyList<string> Hosts,
    IReadOnlyList<ExtensionProviderDto> Providers,
    bool Nsfw,
    string? Changelog,
    // Built against a provider contract this Reelay can load.
    bool IsCompatible,
    string? InstalledVersion,
    bool UpdateAvailable,
    IReadOnlyList<string> NewHosts);

/// <summary>Error: why the extension host has not loaded it (null when it has, or when there is no extension host).</summary>
public sealed record InstalledExtensionDto(
    string Id,
    string Name,
    string Version,
    Guid RepositoryId,
    IReadOnlyList<string> Hosts,
    IReadOnlyList<string> ProviderKeys,
    DateTimeOffset InstalledAt,
    string? LatestVersion,
    bool IsLoaded,
    string? Error);

// ---------- settings / api keys ----------

public sealed record SettingDto(
    string Key,
    // Masked ("••••") for secrets.
    string? Value,
    bool IsSecret,
    // "Default", "ConfigFile", "Environment", "Database"
    string Source,
    string? Description,
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy,
    // Bootstrap keys (App:DataDirectory, Database:*, Security:*) can only be set in config.ini/env.
    bool IsReadOnly = false);

public sealed record UpdateSettingDto(string? Value);

public sealed record ApiKeyDto(Guid Id, string Name, string Prefix, string Role, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);

public sealed record CreateApiKeyDto(string Name, string Role);

/// <summary>The only time the full key is shown.</summary>
public sealed record CreatedApiKeyDto(ApiKeyDto Key, string Secret);

public sealed record ProblemDto(string Title, string? Detail, int Status);

// ---------- misc ----------

public sealed record WhoAmIDto(string? Name, IReadOnlyList<string> Roles, bool IsAdmin);
