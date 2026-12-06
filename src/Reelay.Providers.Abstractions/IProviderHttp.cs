using System.Net;

namespace Reelay.Providers.Abstractions;

/// <summary>
/// HTTP for providers. Sends a consistent, current browser header set and, when a site answers with a
/// bot block, retries through a TLS-impersonating client (curl-impersonate). Never throws for HTTP
/// status codes; network errors and timeouts surface as <see cref="ProviderHttpResponse.Error"/>.
/// </summary>
public interface IProviderHttp
{
    Task<ProviderHttpResponse> SendAsync(ProviderHttpRequest request, CancellationToken cancellationToken);

    /// <summary>User-Agent the client presents; use it in <see cref="ResolvedStream.Headers"/> so the CDN sees the same browser.</summary>
    string UserAgent { get; }

    /// <summary>
    /// TLS fingerprint target ("chrome") for <see cref="ResolvedStream.Impersonate"/> when a CDN rejects non-browser
    /// TLS; null when the host has no impersonation available.
    /// </summary>
    string? ImpersonationTarget { get; }
}

public sealed record ProviderHttpRequest
{
    public required Uri Url { get; init; }
    public HttpMethod Method { get; init; } = HttpMethod.Get;

    /// <summary>Page the request comes from; sets Referer and Origin and Sec-Fetch-Site.</summary>
    public Uri? Referer { get; init; }

    /// <summary>Extra/override headers.</summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    /// <summary>Body for POST etc.; sent as is.</summary>
    public string? Body { get; init; }
    public string? ContentType { get; init; }

    /// <summary>"document" (a page) or "empty" (fetch/XHR). Drives Accept/Sec-Fetch-* headers.</summary>
    public string Destination { get; init; } = "empty";

    /// <summary>Force the impersonating client right away (known-strict sites).</summary>
    public bool ForceImpersonation { get; init; }

    public TimeSpan? Timeout { get; init; }
}

public sealed record ProviderHttpResponse
{
    public HttpStatusCode StatusCode { get; init; }
    public string Body { get; init; } = string.Empty;
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
    public Uri? FinalUrl { get; init; }

    /// <summary>Whether the answer came through the impersonating client.</summary>
    public bool Impersonated { get; init; }

    /// <summary>Network error / timeout description; StatusCode is 0 then.</summary>
    public string? Error { get; init; }

    /// <summary>The response looks like a bot challenge (Cloudflare, captcha…), even after impersonation.</summary>
    public bool LooksBlocked { get; init; }

    public bool IsSuccess => Error is null && (int)StatusCode is >= 200 and < 300 && !LooksBlocked;

    /// <summary>Maps the response to the outcome a provider should report when it can't continue.</summary>
    public ResolveOutcome FailureOutcome => this switch
    {
        { Error: not null } => ResolveOutcome.Unreachable,
        { LooksBlocked: true } => ResolveOutcome.Blocked,
        { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone } => ResolveOutcome.NotAvailable,
        { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.UnavailableForLegalReasons or HttpStatusCode.TooManyRequests } => ResolveOutcome.Blocked,
        { StatusCode: >= HttpStatusCode.InternalServerError } => ResolveOutcome.Unreachable,
        _ => ResolveOutcome.Error,
    };

    public string Describe() => Error ?? $"HTTP {(int)StatusCode}{(LooksBlocked ? " (bot challenge)" : "")}";
}
