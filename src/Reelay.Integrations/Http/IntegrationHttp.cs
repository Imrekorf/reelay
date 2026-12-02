using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Reelay.Integrations.Http;

/// <summary>Names of the HttpClients; base addresses are not baked in (options can change at runtime).</summary>
public static class IntegrationClients
{
    public const string Tmdb = "reelay-tmdb";
    public const string Omdb = "reelay-omdb";
    public const string Radarr = "reelay-radarr";
    public const string Sonarr = "reelay-sonarr";
    public const string Jellyfin = "reelay-jellyfin";
    public const string Bazarr = "reelay-bazarr";
}

/// <summary>An integration answered with an unexpected status.</summary>
public sealed class IntegrationException(string message, HttpStatusCode? status = null, Exception? inner = null)
    : Exception(message, inner)
{
    public HttpStatusCode? Status { get; } = status;
}

internal static class IntegrationHttp
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>"http://host:7878" + "api/v3/movie" (with or without slashes on either side).</summary>
    public static Uri Combine(string baseUrl, string relative)
    {
        var root = baseUrl.Trim();
        if (!root.EndsWith('/'))
            root += "/";
        return new Uri(new Uri(root, UriKind.Absolute), relative.TrimStart('/'));
    }

    public static HttpRequestMessage Json(HttpMethod method, Uri uri, object? body)
    {
        var request = new HttpRequestMessage(method, uri);
        if (body is not null)
            request.Content = JsonContent.Create(body, body.GetType(), options: Web);
        return request;
    }

    public static async Task EnsureSuccessAsync(HttpResponseMessage response, string service, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

        throw new IntegrationException(
            $"{service} answered {(int)response.StatusCode} {response.ReasonPhrase}: {await ReadSnippetAsync(response, ct)}",
            response.StatusCode);
    }

    public static async Task<string> ReadSnippetAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            return Truncate(text.ReplaceLineEndings(" "), 300);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return string.Empty;
        }
    }

    public static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    /// <summary>A short reason for logs/health from any exception a request may throw.</summary>
    public static string Describe(Exception ex) => ex switch
    {
        IntegrationException ie => ie.Message,
        HttpRequestException hre when hre.StatusCode is { } code => $"HTTP {(int)code}: {hre.Message}",
        HttpRequestException hre => hre.InnerException?.Message ?? hre.Message,
        TaskCanceledException => "timed out",
        JsonException => "unexpected response (not the expected JSON)",
        UriFormatException => "invalid base URL",
        _ => ex.Message,
    };

    public static string QueryEscape(string value) => Uri.EscapeDataString(value);

    public static string BuildQuery(params (string Key, string? Value)[] parts)
    {
        var sb = new StringBuilder();
        foreach (var (key, value) in parts)
        {
            if (string.IsNullOrEmpty(value))
                continue;
            sb.Append(sb.Length == 0 ? '?' : '&').Append(key).Append('=').Append(Uri.EscapeDataString(value));
        }
        return sb.ToString();
    }
}
