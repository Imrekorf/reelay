using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Integrations.Http;
using Reelay.Integrations.Options;

namespace Reelay.Integrations.Bazarr;

public interface IBazarrClient
{
    bool IsConfigured { get; }

    /// <summary>Subtitle search for a Radarr movie. Best effort: false + log on failure.</summary>
    Task<bool> SearchMovieAsync(int radarrMovieId, int? radarrMovieFileId, CancellationToken ct);

    /// <summary>Subtitle search for a Sonarr episode. Best effort: false + log on failure.</summary>
    Task<bool> SearchEpisodeAsync(int sonarrSeriesId, int sonarrEpisodeId, int? sonarrEpisodeFileId, CancellationToken ct);

    Task<string?> GetVersionAsync(CancellationToken ct);
}

/// <summary>
/// Bazarr only knows what it synced from Radarr/Sonarr, and its ids are theirs. With the file id the
/// webhook endpoints (<c>POST api/webhooks/radarr|sonarr</c>, the ones Radarr/Sonarr "Connect" call) sync
/// the single item and search its missing subtitles. Without a file id (or on an older Bazarr without
/// webhooks) <c>PATCH api/movies?radarrid=&amp;action=sync</c> then <c>action=search-missing</c> does the same
/// for the movie / the whole series. Authentication: <c>X-API-KEY</c> header.
/// </summary>
public sealed class BazarrClient(
    IHttpClientFactory httpFactory,
    IOptionsMonitor<BazarrOptions> options,
    ILogger<BazarrClient> logger) : IBazarrClient
{
    public bool IsConfigured => options.CurrentValue.IsConfigured;

    public Task<bool> SearchMovieAsync(int radarrMovieId, int? radarrMovieFileId, CancellationToken ct) =>
        RunAsync($"movie {radarrMovieId}", async token =>
        {
            if (radarrMovieFileId is > 0)
            {
                var body = new { eventType = "Download", movie = new { id = radarrMovieId }, movieFile = new { id = radarrMovieFileId } };
                if (await TryWebhookAsync("api/webhooks/radarr", body, token))
                    return;
            }

            await SyncAndSearchAsync($"api/movies?radarrid={radarrMovieId}", token);
        }, ct);

    public Task<bool> SearchEpisodeAsync(int sonarrSeriesId, int sonarrEpisodeId, int? sonarrEpisodeFileId, CancellationToken ct) =>
        RunAsync($"episode {sonarrEpisodeId} of series {sonarrSeriesId}", async token =>
        {
            if (sonarrEpisodeFileId is > 0)
            {
                var body = new
                {
                    eventType = "Download",
                    episodes = new[] { new { id = sonarrEpisodeId } },
                    episodeFiles = new[] { new { id = sonarrEpisodeFileId } },
                };
                if (await TryWebhookAsync("api/webhooks/sonarr", body, token))
                    return;
            }

            await SyncAndSearchAsync($"api/series?seriesid={sonarrSeriesId}", token);
        }, ct);

    public async Task<string?> GetVersionAsync(CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, "api/system/status", null, ct);
        await IntegrationHttp.EnsureSuccessAsync(response, "Bazarr", ct);
        var json = await response.Content.ReadFromJsonAsync<JsonObject>(ct);
        return (json?["data"]?["bazarr_version"] ?? json?["bazarr_version"])?.GetValue<string>();
    }

    private async Task<bool> RunAsync(string what, Func<CancellationToken, Task> action, CancellationToken ct)
    {
        if (!IsConfigured)
            return false;

        // Bazarr searches synchronously inside the request; it keeps going when we stop waiting.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.CurrentValue.TimeoutSeconds)));
        try
        {
            await action(timeout.Token);
            logger.LogInformation("Bazarr searched subtitles for {What}.", what);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation("Asked Bazarr to search subtitles for {What}; still running after {Seconds}s.",
                what, options.CurrentValue.TimeoutSeconds);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Bazarr subtitle search for {What} failed: {Reason}", what, IntegrationHttp.Describe(ex));
            return false;
        }
    }

    /// <summary>False when this Bazarr has no webhook endpoint (404/405), so the caller falls back.</summary>
    private async Task<bool> TryWebhookAsync(string path, object body, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, path, body, ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            return false;

        await IntegrationHttp.EnsureSuccessAsync(response, "Bazarr", ct);
        var message = await IntegrationHttp.ReadSnippetAsync(response, ct);
        if (message.Contains("Finished", StringComparison.OrdinalIgnoreCase))
            return true;

        // 200 but nothing done ("No episode found…", "Nothing to do"): Bazarr hasn't synced the item yet.
        logger.LogDebug("Bazarr webhook {Path}: {Message}; falling back to sync + search.", path, message);
        return false;
    }

    private async Task SyncAndSearchAsync(string itemQuery, CancellationToken ct)
    {
        await PatchAsync($"{itemQuery}&action=sync", ct);
        await PatchAsync($"{itemQuery}&action=search-missing", ct);
    }

    private async Task PatchAsync(string pathAndQuery, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Patch, pathAndQuery, null, ct);
        await IntegrationHttp.EnsureSuccessAsync(response, "Bazarr", ct);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var o = options.CurrentValue;
        if (!o.IsConfigured)
            throw new IntegrationException("Bazarr is not configured (Bazarr:BaseUrl, Bazarr:ApiKey).");

        using var request = IntegrationHttp.Json(method, IntegrationHttp.Combine(o.BaseUrl!, path), body);
        request.Headers.Add("X-API-KEY", o.ApiKey!.Trim());
        return await httpFactory.CreateClient(IntegrationClients.Bazarr).SendAsync(request, ct);
    }
}
