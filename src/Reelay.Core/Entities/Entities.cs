using Reelay.Providers.Abstractions;

namespace Reelay.Core.Entities;

public enum RequestStatus { Pending, Active, Completed, PartiallyCompleted, Failed, Cancelled }

public enum JobStatus { Pending, Resolving, Downloading, Importing, Completed, Failed, Cancelled, NeedsConfirmation }

public enum RequestSource { Web, Api, Seerr }

public enum AttemptStage { Resolve, Download, Validate, Import }

public enum AttemptOutcome
{
    Success,
    NotAvailable,   // neutral
    Blocked,        // bad
    Unreachable,    // bad (mild)
    Error,          // bad
    PartialFailure, // bad, weighted by Progress
    Rejected,       // bad: validation failed (too short, no audio…)
    Expired,        // neutral: signed URL expired, re-resolved
    ImportFailed,   // neutral for the provider
    Cancelled,      // ignored
    LocalError,     // neutral: our side failed (disk full, yt-dlp/ffmpeg missing), not the provider
}

/// <summary>A user/API request for a movie or a set of episodes. Expanded into <see cref="DownloadJob"/>s.</summary>
public class MediaRequest
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public MediaKind Kind { get; set; }
    public int TmdbId { get; set; }
    public string? ImdbId { get; set; }
    public string Title { get; set; } = string.Empty;
    public int? Year { get; set; }
    public string? PosterUrl { get; set; }

    /// <summary>Runtime in minutes from TMDB (movie, or typical episode runtime); used for validation.</summary>
    public int? RuntimeMinutes { get; set; }

    /// <summary>Provider the user chose; null = auto.</summary>
    public string? PreferredProviderKey { get; set; }

    /// <summary>Strict minimum stream height for this request (0 = any); null = Selection:MinHeight/AcceptLowerQuality.</summary>
    public int? MinHeight { get; set; }

    /// <summary>Provider that delivered the last successful job of this request; tried first for the next job.</summary>
    public string? StickyProviderKey { get; set; }

    /// <summary>Restriction for auto-select; empty = all enabled providers. Stored as a comma separated list.</summary>
    public List<string> AllowedProviderKeys { get; set; } = [];

    public RequestSource Source { get; set; } = RequestSource.Web;
    public string? RequestedBy { get; set; }

    /// <summary>External id of the source (e.g. a Seerr request id), for de-duplication.</summary>
    public string? ExternalId { get; set; }

    public RequestStatus Status { get; set; } = RequestStatus.Pending;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }

    public List<DownloadJob> Jobs { get; set; } = [];
}

/// <summary>One movie or one episode to download.</summary>
public class DownloadJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RequestId { get; set; }
    public MediaRequest Request { get; set; } = null!;

    public int? Season { get; set; }
    public int? Episode { get; set; }
    public string? EpisodeTitle { get; set; }
    public int? RuntimeMinutes { get; set; }

    public JobStatus Status { get; set; } = JobStatus.Pending;

    /// <summary>0..1 of the current stage (download progress while Downloading).</summary>
    public double Progress { get; set; }

    /// <summary>Provider currently used, or the one that delivered the file.</summary>
    public string? ProviderKey { get; set; }

    /// <summary>Completed rounds over the candidate list (each round may try several providers).</summary>
    public int Attempts { get; set; }

    public int? Height { get; set; }
    public string? LastError { get; set; }

    /// <summary>The user allowed replacing a file the library already has; otherwise the import waits for confirmation.</summary>
    public bool ReplaceExisting { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Time spent in the successful download (yt-dlp run).</summary>
    public TimeSpan? DownloadDuration { get; set; }

    public long? SizeBytes { get; set; }
    public string? OutputPath { get; set; }

    /// <summary>Earliest time the worker may pick the job up again (backoff).</summary>
    public DateTimeOffset? NotBefore { get; set; }

    /// <summary>Order of jobs within a request (season*1000+episode for TV); the worker processes in this order.</summary>
    public int SortOrder { get; set; }

    public MediaRef ToMediaRef() => new(
        Request.Kind, Request.TmdbId, Request.ImdbId, Request.Title, Request.Year, Season, Episode);
}

/// <summary>One stage of one provider for one job. Raw material for the credibility score.</summary>
public class ProviderAttempt
{
    public long Id { get; set; }
    public string ProviderKey { get; set; } = string.Empty;

    /// <summary>Nullable so jobs can be deleted without losing history.</summary>
    public Guid? JobId { get; set; }

    public AttemptStage Stage { get; set; }
    public AttemptOutcome Outcome { get; set; }
    public int? Height { get; set; }
    public long DurationMs { get; set; }

    /// <summary>Downloads: fraction done when it stopped, 0..1.</summary>
    public double? Progress { get; set; }

    /// <summary>Downloads: average throughput.</summary>
    public double? BytesPerSecond { get; set; }

    /// <summary>Short reason; truncated to 500 characters.</summary>
    public string? Detail { get; set; }

    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Per-provider persistent state. Settings live in <see cref="Setting"/> as "Providers:{key}:{name}".</summary>
public class ProviderState
{
    public string Key { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;

    /// <summary>Lower = tried earlier among equal scores; admin-defined tie breaker.</summary>
    public int Priority { get; set; }

    public int ConsecutiveFailures { get; set; }
    public DateTimeOffset? CooldownUntil { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>What a provider answered for a specific media; speeds up selection and feeds search details.</summary>
public class MediaSourceCacheEntry
{
    public long Id { get; set; }
    public string ProviderKey { get; set; } = string.Empty;
    public MediaKind Kind { get; set; }
    public int TmdbId { get; set; }

    /// <summary>0 for movies (not null, so the unique index works).</summary>
    public int Season { get; set; }
    public int Episode { get; set; }

    public Availability Availability { get; set; }
    public int? Height { get; set; }

    /// <summary>Comma separated ISO codes.</summary>
    public List<string> SubtitleLanguages { get; set; } = [];

    public string? Detail { get; set; }
    public DateTimeOffset CheckedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A configuration override saved from the UI. Key uses ':' like IConfiguration ("Tmdb:ApiKey").</summary>
public class Setting
{
    public string Key { get; set; } = string.Empty;

    /// <summary>Encrypted ("enc:v1:…") when <see cref="IsSecret"/>; the DbContext converts transparently.</summary>
    public string? Value { get; set; }

    public bool IsSecret { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? UpdatedBy { get; set; }
}

public class ApiKey
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;

    /// <summary>First characters of the key, to recognise it in the UI.</summary>
    public string Prefix { get; set; } = string.Empty;

    /// <summary>Hex SHA-256 of the full key.</summary>
    public string KeyHash { get; set; } = string.Empty;

    public string Role { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastUsedAt { get; set; }
}

/// <summary>An extension repository with its pinned signing key and the last index that passed every check.</summary>
public class ExtensionRepository
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Folder URL that index.json, its signature and the packages are relative to.</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>The URL the admin entered (a GitHub repository or an index.json URL).</summary>
    public string SourceUrl { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
    public string PublicKeyPem { get; set; } = string.Empty;
    public string KeyId { get; set; } = string.Empty;

    /// <summary>Key id the current index announced as its successor (key rotation).</summary>
    public string? NextKeyId { get; set; }

    /// <summary>Encrypted GitHub token for a private repository.</summary>
    public string? AccessToken { get; set; }

    public long LastSequence { get; set; }

    /// <summary>The verified index.json.</summary>
    public string IndexJson { get; set; } = string.Empty;

    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastFetchedAt { get; set; }
    public string? LastError { get; set; }
}

/// <summary>An installed extension version, unpacked in <c>{Extensions:Directory}/{Id}/{Version}/</c>.</summary>
public class InstalledExtension
{
    /// <summary>The extension id from the index; one installed version per id.</summary>
    public string Id { get; set; } = string.Empty;

    public Guid RepositoryId { get; set; }
    public ExtensionRepository? Repository { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;

    /// <summary>Entry assembly inside the folder.</summary>
    public string Assembly { get; set; } = string.Empty;

    /// <summary>Hex SHA-256 of the signed package.</summary>
    public string PackageSha256 { get; set; } = string.Empty;

    /// <summary>Hash of the unpacked folder, checked before the extension host loads it.</summary>
    public string ContentSha256 { get; set; } = string.Empty;

    /// <summary>Host patterns the providers may reach (example.to, *.example.to, *).</summary>
    public List<string> Hosts { get; set; } = [];

    /// <summary>Provider keys the index declares; the extension host may only register these for this extension.</summary>
    public List<string> ProviderKeys { get; set; } = [];

    public DateTimeOffset InstalledAt { get; set; } = DateTimeOffset.UtcNow;
}
