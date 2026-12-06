using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Providers.Abstractions;

namespace Reelay.Providers.Http;

/// <summary>
/// <see cref="IProviderHttp"/> on <see cref="HttpClient"/> (HTTP/2 with fallback, brotli/gzip, short-lived cookies
/// per host, Chrome header set). A bot challenge is retried once through curl-impersonate when available.
/// </summary>
public sealed class ProviderHttp : IProviderHttp
{
    public const string HttpClientName = "Reelay.Providers";

    private readonly IHttpClientFactory _clientFactory;
    private readonly IOptionsMonitor<ProviderHttpOptions> _options;
    private readonly ILogger<ProviderHttp> _logger;
    private readonly CurlImpersonateClient _curl;
    private readonly HostCookieJars _cookies;

    public ProviderHttp(
        IHttpClientFactory clientFactory, IOptionsMonitor<ProviderHttpOptions> options, NetworkGuard network, ILogger<ProviderHttp> logger)
    {
        _clientFactory = clientFactory;
        _options = options;
        _logger = logger;
        _curl = new CurlImpersonateClient(() => _options.CurrentValue, network, logger);
        _cookies = new HostCookieJars(() => TimeSpan.FromMinutes(Math.Max(0, _options.CurrentValue.CookieLifetimeMinutes)));
    }

    public string UserAgent => _options.CurrentValue.EffectiveUserAgent;

    /// <summary>The configured impersonation target, or null when curl-impersonate is not available.</summary>
    public string? ImpersonationTarget => _curl.ResolveBinary() is null ? null : _options.CurrentValue.ImpersonateTarget;

    public async Task<ProviderHttpResponse> SendAsync(ProviderHttpRequest request, CancellationToken cancellationToken)
    {
        if (!IsWebUrl(request.Url))
            return ErrorResponse(request, "only absolute http(s) URLs are allowed");

        var options = _options.CurrentValue;
        var timeout = request.Timeout ?? TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds));
        var headers = WithCookies(BrowserHeaders.Build(request, options), request.Url);

        if (request.ForceImpersonation && _curl.ResolveBinary() is { } forcedBinary)
            return await SendImpersonatedAsync(forcedBinary, request, headers, timeout, cancellationToken);

        var response = await SendPlainAsync(request, headers, timeout, options.MaxResponseBytes, cancellationToken);
        if (!response.LooksBlocked || _curl.ResolveBinary() is not { } binary)
            return response;

        _logger.LogDebug("{Host} answered with a bot challenge ({Status}); retrying through curl-impersonate", request.Url.Host, (int)response.StatusCode);
        var impersonated = await SendImpersonatedAsync(binary, request, headers, timeout, cancellationToken);
        return impersonated.Error is null ? impersonated : response;
    }

    private async Task<ProviderHttpResponse> SendImpersonatedAsync(
        string binary, ProviderHttpRequest request, IReadOnlyList<KeyValuePair<string, string>> headers, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var response = await _curl.SendAsync(binary, request, headers, timeout, cancellationToken);
        if (response.Headers.TryGetValue("Set-Cookie", out var setCookie))
            _cookies.Store(response.FinalUrl ?? request.Url, [setCookie]);
        return response;
    }

    private async Task<ProviderHttpResponse> SendPlainAsync(
        ProviderHttpRequest request, IReadOnlyList<KeyValuePair<string, string>> headers, TimeSpan timeout, int maxBytes, CancellationToken cancellationToken)
    {
        using var message = CreateMessage(request, headers);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            using var response = await _clientFactory.CreateClient(HttpClientName)
                .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            return await ToProviderResponseAsync(response, request.Url, maxBytes, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ErrorResponse(request, $"timeout after {timeout.TotalSeconds:0.#}s");
        }
        catch (HttpRequestException ex)
        {
            return ErrorResponse(request, Describe(ex));
        }
        catch (IOException ex)
        {
            return ErrorResponse(request, $"connection: {ex.Message}");
        }
    }

    private static HttpRequestMessage CreateMessage(ProviderHttpRequest request, IReadOnlyList<KeyValuePair<string, string>> headers)
    {
        var message = new HttpRequestMessage(request.Method, request.Url)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        foreach (var (name, value) in headers.Where(h => !h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)))
            message.Headers.TryAddWithoutValidation(name, value);

        if (request.Body is not null)
        {
            message.Content = new StringContent(request.Body, Encoding.UTF8);
            var contentType = request.ContentType ?? headers.FirstOrDefault(h => h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value;
            message.Content.Headers.ContentType = contentType is null ? null : MediaTypeHeaderValue.Parse(contentType);
        }
        return message;
    }

    private async Task<ProviderHttpResponse> ToProviderResponseAsync(HttpResponseMessage response, Uri requestUrl, int maxBytes, CancellationToken cancellationToken)
    {
        var finalUrl = response.RequestMessage?.RequestUri ?? requestUrl;
        if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            _cookies.Store(finalUrl, setCookies);

        var headers = response.Headers.Concat(response.Content.Headers)
            .ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
        var body = await ResponseBody.ReadAsync(response.Content, maxBytes, cancellationToken);
        return new ProviderHttpResponse
        {
            StatusCode = response.StatusCode,
            Body = body,
            Headers = headers,
            FinalUrl = finalUrl,
            LooksBlocked = ChallengeDetector.IsChallenge(response.StatusCode, headers, body),
        };
    }

    private List<KeyValuePair<string, string>> WithCookies(List<KeyValuePair<string, string>> headers, Uri url)
    {
        var explicitCookie = headers.Any(h => h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase));
        if (!explicitCookie && _cookies.CookieHeaderFor(url) is { } cookie)
            headers.Add(new("Cookie", cookie));
        return headers;
    }

    internal static bool IsWebUrl(Uri? url) => url is { IsAbsoluteUri: true, Scheme: "http" or "https" };

    private static ProviderHttpResponse ErrorResponse(ProviderHttpRequest request, string error) => new() { Error = error, FinalUrl = request.Url };

    private static string Describe(HttpRequestException ex) => ex.HttpRequestError switch
    {
        HttpRequestError.NameResolutionError => $"DNS: {ex.Message}",
        HttpRequestError.SecureConnectionError => $"TLS: {ex.InnerException?.Message ?? ex.Message}",
        HttpRequestError.ConnectionError => $"connection: {ex.Message}",
        _ => ex.Message,
    };
}
