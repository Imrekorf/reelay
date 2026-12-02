using System.Text.RegularExpressions;
using Reelay.Providers.Abstractions;

namespace Reelay.Providers.Http;

/// <summary>Builds the header set Chrome sends for a navigation or a fetch, in Chrome's order.</summary>
internal static partial class BrowserHeaders
{
    [GeneratedRegex(@"Chrome/(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex ChromeVersion();

    /// <summary>Headers that identify the browser itself (left to curl-impersonate when it is used).</summary>
    internal static readonly HashSet<string> IdentityHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "User-Agent", "sec-ch-ua", "sec-ch-ua-mobile", "sec-ch-ua-platform",
    };

    /// <summary>The <c>sec-ch-ua</c> value for a Chrome UA, or null when the UA is not Chrome.</summary>
    internal static string? SecChUa(string userAgent)
    {
        var match = ChromeVersion().Match(userAgent);
        if (!match.Success || userAgent.Contains("Edg/", StringComparison.Ordinal))
            return null;
        var major = match.Groups[1].Value;
        return $"\"Chromium\";v=\"{major}\", \"Google Chrome\";v=\"{major}\", \"Not_A Brand\";v=\"99\"";
    }

    internal static List<KeyValuePair<string, string>> Build(ProviderHttpRequest request, ProviderHttpOptions options)
    {
        var navigate = request.Destination is "document" or "iframe";
        var headers = new List<KeyValuePair<string, string>>();
        AddClientHints(headers, options);
        if (navigate)
            headers.Add(new("Upgrade-Insecure-Requests", "1"));
        headers.Add(new("User-Agent", options.EffectiveUserAgent));
        headers.Add(new("Accept", navigate ? NavigationAccept : "*/*"));
        AddFetchMetadata(headers, request, navigate);
        headers.Add(new("Accept-Language", options.AcceptLanguage));
        headers.Add(new("Priority", navigate ? "u=0, i" : "u=1, i"));
        ApplyOverrides(headers, request.Headers);
        return headers;
    }

    private const string NavigationAccept =
        "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,image/apng,*/*;q=0.8,application/signed-exchange;v=b3;q=0.7";

    private static void AddClientHints(List<KeyValuePair<string, string>> headers, ProviderHttpOptions options)
    {
        if (SecChUa(options.EffectiveUserAgent) is not { } chUa)
            return;
        headers.Add(new("sec-ch-ua", chUa));
        headers.Add(new("sec-ch-ua-mobile", "?0"));
        headers.Add(new("sec-ch-ua-platform", $"\"{options.Platform}\""));
    }

    private static void AddFetchMetadata(List<KeyValuePair<string, string>> headers, ProviderHttpRequest request, bool navigate)
    {
        var site = FetchSite(request.Url, request.Referer);
        if (request.Referer is not null && NeedsOrigin(request, site))
            headers.Add(new("Origin", OriginOf(request.Referer)));
        headers.Add(new("Sec-Fetch-Site", site));
        headers.Add(new("Sec-Fetch-Mode", navigate ? "navigate" : "cors"));
        if (request.Destination == "document")
            headers.Add(new("Sec-Fetch-User", "?1"));
        headers.Add(new("Sec-Fetch-Dest", request.Destination));
        if (request.Referer is not null)
            headers.Add(new("Referer", request.Referer.AbsoluteUri));
    }

    // Provider headers replace defaults of the same name; an empty value removes the header.
    private static void ApplyOverrides(List<KeyValuePair<string, string>> headers, IReadOnlyDictionary<string, string>? overrides)
    {
        foreach (var (name, value) in overrides ?? new Dictionary<string, string>())
        {
            headers.RemoveAll(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(value))
                headers.Add(new(name, value));
        }
    }

    /// <summary>"none", "same-origin", "same-site" or "cross-site", like Chrome computes Sec-Fetch-Site.</summary>
    internal static string FetchSite(Uri target, Uri? referer)
    {
        if (referer is null)
            return "none";
        if (string.Equals(OriginOf(target), OriginOf(referer), StringComparison.OrdinalIgnoreCase))
            return "same-origin";
        return string.Equals(SiteOf(target.Host), SiteOf(referer.Host), StringComparison.OrdinalIgnoreCase) && target.Scheme == referer.Scheme
            ? "same-site"
            : "cross-site";
    }

    internal static string OriginOf(Uri uri) => uri.GetLeftPart(UriPartial.Authority);

    // Approximation of the registrable domain (last two labels); good enough for Sec-Fetch-Site.
    private static string SiteOf(string host)
    {
        var parts = host.Split('.');
        return parts.Length <= 2 ? host : string.Join('.', parts[^2..]);
    }

    // Chrome sends Origin on CORS requests (cross-origin fetches) and on every non-GET/HEAD request.
    private static bool NeedsOrigin(ProviderHttpRequest request, string site)
    {
        var unsafeMethod = request.Method != HttpMethod.Get && request.Method != HttpMethod.Head;
        if (request.Destination is "document" or "iframe")
            return unsafeMethod;
        return unsafeMethod || site != "same-origin";
    }
}
