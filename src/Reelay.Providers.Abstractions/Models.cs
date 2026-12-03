namespace Reelay.Providers.Abstractions;

public enum MediaKind
{
    Movie = 1,
    Tv = 2,
}

/// <summary>What is being looked for. Season/Episode are set for <see cref="MediaKind.Tv"/> only.</summary>
public sealed record MediaRef(
    MediaKind Kind,
    int TmdbId,
    string? ImdbId,
    string Title,
    int? Year,
    int? Season = null,
    int? Episode = null)
{
    public override string ToString() =>
        Kind == MediaKind.Movie ? $"{Title} ({Year})" : $"{Title} S{Season:00}E{Episode:00}";
}

public enum StreamFormat
{
    Hls,
    Mp4,
    Dash,
}

public sealed record SubtitleTrack(
    // <summary>ISO 639-1 code when known ("en"), otherwise the provider's label lowercased.</summary>
    string Language,
    string Label,
    Uri Url,
    // <summary>"vtt", "srt", "ass"…</summary>
    string Format);

/// <summary>A playable stream found by a provider.</summary>
public sealed record ResolvedStream
{
    public required Uri Url { get; init; }
    public StreamFormat Format { get; init; } = StreamFormat.Hls;

    // <summary>Headers the CDN needs for the playlist and the segments (Referer, Origin, User-Agent…).</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    // <summary>
    // TLS/HTTP fingerprint the CDN requires, e.g. "chrome"; passed to yt-dlp as --impersonate. Null = plain.
    // </summary>
    public string? Impersonate { get; init; }

    /// <summary>
    /// The HLS segments are MPEG-TS hidden behind a small PNG image, so the downloader must read them as MPEG-TS.
    /// Set by the playlist probe.
    /// </summary>
    public bool DisguisedSegments { get; init; }

    // <summary>Vertical resolution if the provider tells it (or the master playlist shows it).</summary>
    public int? Height { get; init; }

    public IReadOnlyList<SubtitleTrack> Subtitles { get; init; } = [];

    /// <summary>ISO 639-1 code of the (default) audio track when known; lets the engine prefer Downloader:PreferredAudioLanguages.</summary>
    public string? AudioLanguage { get; init; }

    // <summary>When signed URLs stop working, if known.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    // <summary>Provider specific label ("server 2", "Alpha"), for logs.</summary>
    public string? Label { get; init; }
}

public enum ResolveOutcome
{
    Success,

    // <summary>The provider doesn't have this title (404, empty source list). Neutral for the score.</summary>
    NotAvailable,

    // <summary>Bot protection / 401 / 403 / 451 / captcha.</summary>
    Blocked,

    // <summary>Timeout, DNS, connection refused, 5xx.</summary>
    Unreachable,

    // <summary>Unexpected answer (changed API, decryption failed…).</summary>
    Error,
}

public sealed record ResolveResult(ResolveOutcome Outcome, IReadOnlyList<ResolvedStream> Streams, string? Detail = null)
{
    public static ResolveResult Found(params ResolvedStream[] streams) =>
        streams.Length == 0 ? NotFound("no streams") : new(ResolveOutcome.Success, streams);

    public static ResolveResult Found(IReadOnlyList<ResolvedStream> streams) =>
        streams.Count == 0 ? NotFound("no streams") : new(ResolveOutcome.Success, streams);

    public static ResolveResult NotFound(string? detail = null) => new(ResolveOutcome.NotAvailable, [], detail);
    public static ResolveResult Fail(ResolveOutcome outcome, string detail) => new(outcome, [], detail);
}

public enum Availability
{
    Available,
    NotAvailable,
    Unknown,
}

public sealed record AvailabilityResult(Availability Availability, string? Detail = null)
{
    public static readonly AvailabilityResult Yes = new(Availability.Available);
    public static readonly AvailabilityResult No = new(Availability.NotAvailable);
    public static AvailabilityResult Unknown(string detail) => new(Availability.Unknown, detail);
}

/// <summary>A setting a provider accepts; shown and editable on the settings page.</summary>
public sealed record ProviderSettingDefinition(
    string Name,
    string Description,
    string? DefaultValue = null,
    bool IsSecret = false);

public sealed record ProviderDescriptor
{
    // <summary>Stable, lowercase identifier ("vidlink"). Stored in the database; never change it.</summary>
    public required string Key { get; init; }

    public required string DisplayName { get; init; }
    public bool SupportsMovies { get; init; } = true;
    public bool SupportsTv { get; init; } = true;

    // <summary>Settings the provider reads from <see cref="ProviderContext.Settings"/>. Include "BaseUrl".</summary>
    public IReadOnlyList<ProviderSettingDefinition> Settings { get; init; } = [];

    // <summary>Default enabled state the first time the provider is seen.</summary>
    public bool EnabledByDefault { get; init; } = true;

    public bool Supports(MediaKind kind) => kind == MediaKind.Movie ? SupportsMovies : SupportsTv;
}
