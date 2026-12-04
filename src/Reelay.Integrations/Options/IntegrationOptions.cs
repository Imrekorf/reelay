namespace Reelay.Integrations.Options;

// Options of the external services. Empty BaseUrl/ApiKey = the integration is off (never an error).
// Secret properties contain ApiKey/Token in their name: the settings page masks and encrypts them by name.
// Read through IOptionsMonitor<T>; clients build every request from the current values.

public sealed class TmdbOptions
{
    public const string Section = "Tmdb";

    public string BaseUrl { get; set; } = "https://api.themoviedb.org/3/";

    /// <summary>API read access token (v4 "Bearer"). Preferred over <see cref="ApiKey"/>.</summary>
    public string? BearerToken { get; set; }

    /// <summary>API key (v3), sent as api_key query parameter when no bearer token is set.</summary>
    public string? ApiKey { get; set; }

    public string ImageBaseUrl { get; set; } = "https://image.tmdb.org/t/p/";
    public string PosterSize { get; set; } = "w500";
    public string BackdropSize { get; set; } = "w1280";

    /// <summary>Language of titles and overviews (TMDB "language" parameter).</summary>
    public string Language { get; set; } = "en-US";

    /// <summary>How long details (with seasons and episodes) are cached in memory.</summary>
    public int CacheMinutes { get; set; } = 10;

    /// <summary>Season requests run in parallel for TV details.</summary>
    public int MaxParallelRequests { get; set; } = 4;

    /// <summary><see cref="BearerToken"/> as sent: trimmed, null when blank.</summary>
    public string? Bearer => OptionText.Clean(BearerToken);

    /// <summary><see cref="ApiKey"/> as sent: trimmed, null when blank.</summary>
    public string? Key => OptionText.Clean(ApiKey);

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl) && (Bearer is not null || Key is not null);
}

/// <summary>Optional: IMDb id lookups TMDB can't answer, IMDb rating.</summary>
public sealed class OmdbOptions
{
    public const string Section = "Omdb";

    public string BaseUrl { get; set; } = "https://www.omdbapi.com/";

    /// <summary>The key, or the whole link from OMDb's e-mail (http://www.omdbapi.com/?i=tt…&amp;apikey=…).</summary>
    public string? ApiKey { get; set; }

    /// <summary><see cref="ApiKey"/>, or its apikey parameter when it is a link.</summary>
    public string? Key => KeyFromLink(OptionText.Clean(ApiKey));

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl) && Key is not null;

    private static string? KeyFromLink(string? value)
    {
        if (value is null || !value.Contains('?'))
            return value;
        return value[(value.IndexOf('?') + 1)..].Split('&')
            .Select(part => part.Split('=', 2))
            .Where(pair => pair.Length == 2 && pair[0].Equals("apikey", StringComparison.OrdinalIgnoreCase))
            .Select(pair => OptionText.Clean(Uri.UnescapeDataString(pair[1])))
            .FirstOrDefault();
    }
}

/// <summary>Shared by Radarr and Sonarr (same v3 API).</summary>
public abstract class ArrOptions
{
    /// <summary>e.g. http://radarr:7878. Empty = not used.</summary>
    public string? BaseUrl { get; set; }

    public string? ApiKey { get; set; }

    /// <summary>
    /// Root folder for titles Reelay adds, as Radarr/Sonarr see it (e.g. "/media/movies"). Empty: the
    /// library's movies/shows folder mapped through Import:ArrRootPath. Added to Radarr/Sonarr when missing.
    /// </summary>
    public string? RootFolderPath { get; set; }

    /// <summary>Quality profile for titles Reelay adds; 0 or unknown = the first profile.</summary>
    public int QualityProfileId { get; set; }

    /// <summary>Monitor added titles. false (default): Radarr/Sonarr never search for them themselves.</summary>
    public bool Monitored { get; set; }

    /// <summary><see cref="ApiKey"/> as sent: trimmed, null when blank.</summary>
    public string? Key => OptionText.Clean(ApiKey);

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl) && Key is not null;
}

public sealed class RadarrOptions : ArrOptions
{
    public const string Section = "Radarr";
}

public sealed class SonarrOptions : ArrOptions
{
    public const string Section = "Sonarr";
}

public sealed class JellyfinOptions
{
    public const string Section = "Jellyfin";

    /// <summary>e.g. http://jellyfin:8096. Empty = not used.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Dashboard → API Keys.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Jellyfin as the browser reaches it (links to "Play on Jellyfin"). Empty = <see cref="BaseUrl"/>.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>Library:RootPath as Jellyfin sees it, if it mounts the library elsewhere. Empty = same path.</summary>
    public string? LibraryRootPath { get; set; }

    /// <summary><see cref="ApiKey"/> as sent: trimmed, null when blank.</summary>
    public string? Key => OptionText.Clean(ApiKey);

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl) && Key is not null;
}

public sealed class BazarrOptions
{
    public const string Section = "Bazarr";

    /// <summary>e.g. http://bazarr:6767. Empty = not used.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Settings → General → Security → API Key.</summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// How long to wait for Bazarr's subtitle search. Bazarr keeps searching after this; only the wait ends.
    /// </summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary><see cref="ApiKey"/> as sent: trimmed, null when blank.</summary>
    public string? Key => OptionText.Clean(ApiKey);

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl) && Key is not null;
}
