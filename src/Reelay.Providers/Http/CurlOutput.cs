using System.Net;

namespace Reelay.Providers.Http;

/// <summary>Parses what curl writes for <c>--dump-header</c> and <c>--write-out "%{http_code} %{url_effective}"</c>.</summary>
internal static class CurlOutput
{
    public const string WriteOutFormat = "%{http_code} %{url_effective}";

    /// <summary>Status and headers of the last response block (earlier blocks are redirect hops or 100-continue).</summary>
    public static (HttpStatusCode Status, Dictionary<string, string> Headers) ParseHeaderDump(string raw)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        HttpStatusCode status = 0;
        foreach (var line in raw.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (line.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
            {
                headers.Clear();
                status = ParseStatusLine(line);
            }
            else if (line.IndexOf(':') is var colon and > 0)
            {
                var name = line[..colon].Trim();
                var value = line[(colon + 1)..].Trim();
                headers[name] = headers.TryGetValue(name, out var existing) ? existing + ", " + value : value;
            }
        }
        return (status, headers);
    }

    public static (HttpStatusCode Status, Uri? FinalUrl) ParseWriteOut(string stdout)
    {
        var parts = stdout.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var status = parts.Length > 0 && int.TryParse(parts[0], out var code) ? (HttpStatusCode)code : 0;
        var url = parts.Length > 1 && Uri.TryCreate(parts[1], UriKind.Absolute, out var u) ? u : null;
        return (status, url);
    }

    private static HttpStatusCode ParseStatusLine(string line)
    {
        var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 && int.TryParse(parts[1], out var code) ? (HttpStatusCode)code : 0;
    }
}
