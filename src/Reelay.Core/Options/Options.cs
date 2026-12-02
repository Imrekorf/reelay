namespace Reelay.Core.Options;

// Every option class binds to the section named in `Section`. Values come from defaults here →
// config.ini → environment (Section__Key or REELAY_Section__Key) → database overrides (settings page).
// Read through IOptionsMonitor<T> so UI changes apply without restart.

public sealed class AppOptions
{
    public const string Section = "App";

    /// <summary>Display name (page titles, release group default, user agent of integrations).</summary>
    public string Name { get; set; } = "Reelay";

    /// <summary>Database, key file, logs, default config.ini location.</summary>
    public string DataDirectory { get; set; } = "data";

    /// <summary>Public base URL of the web UI, used in links (optional).</summary>
    public string? PublicUrl { get; set; }
}

public sealed class LibraryOptions
{
    public const string Section = "Library";

    /// <summary>Root of the media library as Reelay sees it (shared with Jellyfin/Radarr/Sonarr).</summary>
    public string RootPath { get; set; } = "media";

    /// <summary>Relative to RootPath, or absolute.</summary>
    public string MoviesFolder { get; set; } = "movies";
    public string ShowsFolder { get; set; } = "shows";

    /// <summary>Dot-folder under RootPath for downloads in progress (ignored by Jellyfin).</summary>
    public string StagingFolder { get; set; } = ".reelay-staging";

    /// <summary>Dot-folder under RootPath where finished files wait for Radarr/Sonarr to import them.</summary>
    public string ImportFolder { get; set; } = ".reelay-import";

    /// <summary>Append " [tmdbid-123]" to movie/show folder names (exact Jellyfin matching).</summary>
    public bool IncludeTmdbIdInFolderName { get; set; } = true;
}

public enum ImportMode
{
    /// <summary>Hand the file to Radarr/Sonarr (Bazarr then fetches subtitles); direct move as fallback.</summary>
    Arr,

    /// <summary>Move into the library and tell Jellyfin.</summary>
    Direct,
}

public sealed class ImportOptions
{
    public const string Section = "Import";

    public ImportMode Mode { get; set; } = ImportMode.Arr;

    /// <summary>Library:RootPath as Radarr/Sonarr see it, if they mount it elsewhere. Empty = same.</summary>
    public string? ArrRootPath { get; set; }

    /// <summary>Add missing titles to Radarr/Sonarr (unmonitored, no search) so the import works.</summary>
    public bool AddMissingTitles { get; set; } = true;

    /// <summary>Release group in release names; empty = App:Name.</summary>
    public string? ReleaseGroup { get; set; }

    public int TimeoutMinutes { get; set; } = 10;

    /// <summary>Ask Bazarr directly to search subtitles after an import (when Bazarr is configured).</summary>
    public bool TriggerBazarr { get; set; } = true;

    /// <summary>Tell Jellyfin about new files (Direct mode, or always when Arr has no Jellyfin connection).</summary>
    public bool NotifyJellyfin { get; set; } = true;
}

public sealed class DownloaderOptions
{
    public const string Section = "Downloader";

    /// <summary>Executable name (looked up on PATH) or full path.</summary>
    public string YtDlpPath { get; set; } = "yt-dlp";
    public string FfmpegPath { get; set; } = "ffmpeg";
    public string FfprobePath { get; set; } = "ffprobe";

    /// <summary>HLS fragments downloaded in parallel (yt-dlp -N).</summary>
    public int ConcurrentFragments { get; set; } = 16;

    public int Retries { get; set; } = 5;
    public int FragmentRetries { get; set; } = 10;

    /// <summary>Output container: mkv or mp4.</summary>
    public string Container { get; set; } = "mkv";

    public int TimeoutMinutes { get; set; } = 180;

    /// <summary>Free space that must remain on the staging volume, GB; 0 = off.</summary>
    public double MinimumFreeSpaceGb { get; set; } = 5;

    /// <summary>
    /// yt-dlp external downloader for plain HTTP(S) files; "aria2c" (default) splits a file over
    /// <see cref="Aria2cConnections"/> connections. Empty = yt-dlp's native downloader. HLS always uses the
    /// native downloader with <see cref="ConcurrentFragments"/>, as does any stream that needs TLS impersonation.
    /// </summary>
    public string? ExternalDownloader { get; set; } = "aria2c";

    /// <summary>aria2c executable (name on PATH or full path). Missing binary = native downloader (warned once).</summary>
    public string Aria2cPath { get; set; } = "aria2c";

    /// <summary>aria2c connections per file (-x/-s/-j).</summary>
    public int Aria2cConnections { get; set; } = 16;

    /// <summary>Extra aria2c arguments (space separated, advanced).</summary>
    public string? Aria2cArgs { get; set; }

    /// <summary>
    /// When a download without impersonation is blocked (403), retry it once with yt-dlp's native downloader
    /// impersonating this client ("chrome"). Empty = no such retry.
    /// </summary>
    public string? FallbackImpersonate { get; set; } = "chrome";

    /// <summary>Extra yt-dlp arguments (space separated, advanced).</summary>
    public string? ExtraArguments { get; set; }

    /// <summary>Subtitle languages to keep from providers (ISO 639-1); empty = all.</summary>
    public List<string> SubtitleLanguages { get; set; } = ["en"];

    /// <summary>Audio languages in order of preference, for streams with several audio tracks.</summary>
    public List<string> PreferredAudioLanguages { get; set; } = ["en"];
}

public sealed class QueueOptions
{
    public const string Section = "Queue";

    /// <summary>Jobs processed at the same time (each runs one yt-dlp).</summary>
    public int MaxParallelJobs { get; set; } = 2;

    /// <summary>Rounds over all candidates before a job is Failed.</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>Backoff after a failed round: attempts × this.</summary>
    public int RetryDelayMinutes { get; set; } = 15;

    /// <summary>Idle poll; new requests also wake the worker immediately.</summary>
    public int PollIntervalSeconds { get; set; } = 15;
}

public sealed class SelectionOptions
{
    public const string Section = "Selection";

    /// <summary>Streams at least this tall are taken immediately.</summary>
    public int MinHeight { get; set; } = 720;

    /// <summary>Take a lower stream from the current candidate rather than trying the next provider.</summary>
    public bool AcceptLowerQuality { get; set; } = true;

    /// <summary>Start the next candidate's resolve in parallel when the current one hasn't answered after this; 0 = off.</summary>
    public double HedgeAfterSeconds { get; set; } = 6;

    public int ResolveTimeoutSeconds { get; set; } = 25;

    /// <summary>Resolve the next episode while the current one downloads.</summary>
    public bool LookAhead { get; set; } = true;

    /// <summary>How long a cached availability answer is trusted.</summary>
    public int SourceCacheHours { get; set; } = 24;

    /// <summary>Re-resolve the same provider this many times when its signed URL expires mid-download.</summary>
    public int ReResolveOnExpiry { get; set; } = 1;
}

public sealed class ScoringOptions
{
    public const string Section = "Scoring";

    public int WindowDays { get; set; } = 30;
    public double HalfLifeDays { get; set; } = 7;
    public int RetentionDays { get; set; } = 180;
    public double ReliabilityWeight { get; set; } = 0.6;
    public double SpeedWeight { get; set; } = 0.2;
    public double AvailabilityWeight { get; set; } = 0.2;
    public int CooldownFailures { get; set; } = 3;
    public int CooldownMinutes { get; set; } = 60;
}

public sealed class ValidationOptions
{
    public const string Section = "Validation";

    /// <summary>Reject files shorter than this fraction of TMDB's runtime (trailers, ads); 0 = off.</summary>
    public double MinRuntimeRatio { get; set; } = 0.5;

    public bool RequireAudio { get; set; } = true;
}

public sealed class ProvidersOptions
{
    public const string Section = "Providers";

    /// <summary>Folder with extension assemblies (one sub-folder or dll per plugin). Empty = no plugins.</summary>
    public string? PluginDirectory { get; set; }

    // Per-provider settings: Providers:{key}:{SettingName}, e.g. Providers:vidlink:BaseUrl.
}

// HTTP options for providers ("Http" section) live in Reelay.Providers (ProviderHttpOptions).

public sealed class SearchOptions
{
    public const string Section = "Search";

    public int AvailabilityTimeoutSeconds { get; set; } = 8;
    public int MaxResults { get; set; } = 20;
}
