using System.Collections.Concurrent;
using System.Net;

namespace Reelay.Providers.Http;

/// <summary>One cookie container per host, replaced once it is older than the configured lifetime.</summary>
internal sealed class HostCookieJars(Func<TimeSpan> lifetime)
{
    private readonly ConcurrentDictionary<string, Jar> _jars = new(StringComparer.OrdinalIgnoreCase);

    public string? CookieHeaderFor(Uri url)
    {
        var header = JarFor(url).Container.GetCookieHeader(url);
        return string.IsNullOrEmpty(header) ? null : header;
    }

    /// <summary>Stores Set-Cookie values; malformed cookies are ignored like a browser would.</summary>
    public void Store(Uri url, IEnumerable<string> setCookieHeaders)
    {
        var jar = JarFor(url);
        foreach (var value in setCookieHeaders)
        {
            try
            {
                jar.Container.SetCookies(url, value);
            }
            catch (CookieException)
            {
            }
        }
    }

    private Jar JarFor(Uri url)
    {
        var now = DateTimeOffset.UtcNow;
        return _jars.AddOrUpdate(url.Host, _ => new Jar(now), (_, jar) => now - jar.Created > lifetime() ? new Jar(now) : jar);
    }

    private sealed record Jar(DateTimeOffset Created)
    {
        public CookieContainer Container { get; } = new();
    }
}
