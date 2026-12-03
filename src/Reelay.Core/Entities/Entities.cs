using Reelay.Providers.Abstractions;

namespace Reelay.Core.Entities;

public enum RequestStatus { Pending, Active, Completed, PartiallyCompleted, Failed, Cancelled }

public enum JobStatus { Pending, Resolving, Downloading, Importing, Completed, Failed, Cancelled }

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
