using System.Net;

namespace Reelay.Providers.Http;

/// <summary>Recognises bot challenges / WAF blocks (Cloudflare, DDoS-Guard, captchas…) in a response.</summary>
public static class ChallengeDetector
{
    private const int ScanLimit = 64 * 1024;

    // Markers that only appear on challenge / block pages, never in a normal API answer.
    private static readonly string[] StrongMarkers =
    [
        "<title>Just a moment...</title>",
        "cf-browser-verification",
        "/cdn-cgi/challenge-platform/",
        "window._cf_chl_opt",
        "cf_chl_",
        "Attention Required! | Cloudflare",
        "cf-error-details",
        "Checking your browser before accessing",
        "DDoS-Guard",
        "ddos-guard.net/",
        "_Incapsula_Resource",
        "px-captcha",
        "Please enable JS and disable any ad blocker",
        "captcha-delivery.com",
    ];

    // Captcha widgets: only count on error statuses, a normal page may embed them.
    private static readonly string[] CaptchaMarkers =
    [
        "g-recaptcha",
        "h-captcha",
        "hcaptcha.com",
        "challenges.cloudflare.com/turnstile",
        "cf-turnstile",
        "captcha",
    ];

    /// <summary>True when the response is a bot challenge or a WAF block page.</summary>
    public static bool IsChallenge(HttpStatusCode status, IReadOnlyDictionary<string, string> headers, string? body)
    {
        if (Header(headers, "cf-mitigated")?.Contains("challenge", StringComparison.OrdinalIgnoreCase) == true)
            return true;

        if (string.IsNullOrEmpty(body) || !LooksLikeHtml(headers, body))
            return false;

        // Challenge pages are small; scanning only the start keeps big pages cheap.
        var head = body.Length > ScanLimit ? body[..ScanLimit] : body;

        if (StrongMarkers.Any(m => head.Contains(m, StringComparison.OrdinalIgnoreCase)))
            return true;

        var code = (int)status;
        var errorStatus = code is 401 or 403 or 429 or 503;
        return errorStatus && CaptchaMarkers.Any(m => head.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    private static bool LooksLikeHtml(IReadOnlyDictionary<string, string> headers, string body)
    {
        return Header(headers, "content-type")?.Contains("html", StringComparison.OrdinalIgnoreCase) == true
               || body.AsSpan().TrimStart().StartsWith("<", StringComparison.Ordinal);
    }

    private static string? Header(IReadOnlyDictionary<string, string> headers, string name) =>
        headers.TryGetValue(name, out var value)
            ? value
            : headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
}
