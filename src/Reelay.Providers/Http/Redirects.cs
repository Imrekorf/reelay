using System.Net;
using Reelay.Providers.Abstractions;

namespace Reelay.Providers.Http;

/// <summary>How a redirect is followed, hop by hop, so each hop can be checked before it is sent.</summary>
internal static class Redirects
{
    public const int Max = 10;

    /// <summary>The http(s) URL a 301/302/303/307/308 answer points to, or null when the answer is no redirect.</summary>
    public static Uri? Target(HttpStatusCode status, IReadOnlyDictionary<string, string> headers, Uri current) =>
        (int)status is 301 or 302 or 303 or 307 or 308
        && headers.TryGetValue("Location", out var location)
        && Uri.TryCreate(current, location, out var next)
        && ProviderHttp.IsWebUrl(next)
            ? next
            : null;

    private static readonly string[] SameHostHeaders = ["Cookie", "Authorization"];

    // As browsers and curl --location do: 303 (except HEAD) and 301/302 after POST continue as GET without body.
    // Credentials the caller set stay with the host they were meant for.
    public static ProviderHttpRequest Follow(ProviderHttpRequest request, Uri next, HttpStatusCode status)
    {
        var becomesGet = status == HttpStatusCode.SeeOther
            ? request.Method != HttpMethod.Head
            : status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found && request.Method == HttpMethod.Post;
        var followed = becomesGet
            ? request with { Url = next, Method = HttpMethod.Get, Body = null, ContentType = null }
            : request with { Url = next };
        return IsSameHost(request.Url, next) || request.Headers is null
            ? followed
            : followed with { Headers = request.Headers.Where(h => !StaysWithHost(h.Key)).ToDictionary() };
    }

    public static bool IsSameHost(Uri current, Uri next) => next.Host.Equals(current.Host, StringComparison.OrdinalIgnoreCase);

    /// <summary>Headers that are not sent on to another host.</summary>
    public static bool StaysWithHost(string header) => SameHostHeaders.Contains(header, StringComparer.OrdinalIgnoreCase);

    public static string Refused(Uri next) => $"redirect to {next.Host} refused: not among the hosts this request may reach";

    public static string TooMany => $"more than {Max} redirects";
}
