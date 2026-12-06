namespace Reelay.Providers.Http;

/// <summary>Options for <see cref="ProviderHttp"/>, bound to the configuration section <c>"Http"</c>.</summary>
public sealed class ProviderHttpOptions
{
    public const string SectionName = "Http";

    /// <summary>
    /// Built-in User-Agent: a current desktop Chrome on Windows (reduced UA string, as Chrome sends it).
    /// Used when <see cref="UserAgent"/> is empty.
    /// </summary>
    public const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36";

    /// <summary>User-Agent to present. Empty = <see cref="DefaultUserAgent"/>. The sec-ch-ua headers are derived from it.</summary>
    public string UserAgent { get; set; } = string.Empty;

    /// <summary><c>Accept-Language</c> sent with every request.</summary>
    public string AcceptLanguage { get; set; } = "en-US,en;q=0.9";

    /// <summary><c>sec-ch-ua-platform</c> value (without quotes); must match the UA's platform.</summary>
    public string Platform { get; set; } = "Windows";

    /// <summary>
    /// curl-impersonate binary (name on PATH or absolute path). Empty, or not found = impersonation off.
    /// A wrapper script such as <c>curl_chrome131</c> works too (then no <c>--impersonate</c> flag is passed).
    /// </summary>
    public string ImpersonateBinary { get; set; } = "curl-impersonate";

    /// <summary>
    /// Impersonation target passed to curl-impersonate (<c>--impersonate</c>) and reported in
    /// <c>ResolvedStream.Impersonate</c> for yt-dlp's <c>--impersonate</c>.
    /// </summary>
    public string ImpersonateTarget { get; set; } = "chrome";

    /// <summary>Default per-request timeout.</summary>
    public int TimeoutSeconds { get; set; } = 15;

    /// <summary>How long cookies set by a host are kept before that host's cookie jar is dropped.</summary>
    public int CookieLifetimeMinutes { get; set; } = 10;

    /// <summary>Largest response body read (bytes); bigger bodies are truncated. Protects against accidental video downloads.</summary>
    public int MaxResponseBytes { get; set; } = 8 * 1024 * 1024;

    /// <summary>
    /// Let providers and downloads reach loopback, private and link-local addresses. Off: requests that would
    /// reach the local network (router, Jellyfin, Keycloak…) are refused. Only for development against local test servers.
    /// </summary>
    public bool AllowPrivateNetworks { get; set; }

    internal string EffectiveUserAgent => string.IsNullOrWhiteSpace(UserAgent) ? DefaultUserAgent : UserAgent.Trim();
}
