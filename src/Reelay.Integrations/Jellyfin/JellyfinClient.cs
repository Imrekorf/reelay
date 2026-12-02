using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Core.Options;
using Reelay.Integrations.Http;
using Reelay.Integrations.Library;
using Reelay.Integrations.Options;

namespace Reelay.Integrations.Jellyfin;

public interface IJellyfinClient
{
    bool IsConfigured { get; }

    /// <summary>
    /// Tells Jellyfin about new/changed files (local paths; mapped through Jellyfin:LibraryRootPath). Falls back
    /// to a full library refresh when the targeted update is refused. Best effort: false + log on failure.
    /// </summary>
    Task<bool> NotifyChangedAsync(IReadOnlyList<string> localPaths, CancellationToken ct);

    /// <summary>Server version (System/Info/Public) and whether the API key is accepted (System/Info).</summary>
    Task<(string? Version, bool KeyAccepted)> GetStatusAsync(CancellationToken ct);
}

public sealed class JellyfinClient(
    IHttpClientFactory httpFactory,
    IOptionsMonitor<JellyfinOptions> options,
    IOptionsMonitor<LibraryOptions> library,
    ILogger<JellyfinClient> logger) : IJellyfinClient
{
    public bool IsConfigured => options.CurrentValue.IsConfigured;

    public async Task<bool> NotifyChangedAsync(IReadOnlyList<string> localPaths, CancellationToken ct)
    {
        if (!IsConfigured || localPaths.Count == 0)
            return false;

        var root = options.CurrentValue.LibraryRootPath;
        var updates = localPaths
            .Select(p => PathMapper.ToRemote(p, library.CurrentValue.RootPath, root))
            .Distinct()
            .Select(p => new { Path = p, UpdateType = "Created" })
            .ToArray();

        try
        {
            using (var response = await SendAsync(HttpMethod.Post, "Library/Media/Updated", new { Updates = updates }, ct))
            {
                if (response.IsSuccessStatusCode)
                {
                    logger.LogInformation("Told Jellyfin about {Paths}.", string.Join(", ", updates.Select(u => u.Path)));
                    return true;
                }

                logger.LogWarning("Jellyfin refused the media update ({Status}: {Body}); refreshing the whole library instead.",
                    (int)response.StatusCode, await IntegrationHttp.ReadSnippetAsync(response, ct));
            }

            using var refresh = await SendAsync(HttpMethod.Post, "Library/Refresh", null, ct);
            await IntegrationHttp.EnsureSuccessAsync(refresh, "Jellyfin", ct);
            logger.LogInformation("Started a Jellyfin library refresh.");
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Could not notify Jellyfin: {Reason}", IntegrationHttp.Describe(ex));
            return false;
        }
    }

    public async Task<(string? Version, bool KeyAccepted)> GetStatusAsync(CancellationToken ct)
    {
        using var pub = await SendAsync(HttpMethod.Get, "System/Info/Public", null, ct, authenticate: false);
        await IntegrationHttp.EnsureSuccessAsync(pub, "Jellyfin", ct);
        var info = await pub.Content.ReadFromJsonAsync<JsonObject>(ct);
        var version = info?["Version"]?.GetValue<string>();

        using var priv = await SendAsync(HttpMethod.Get, "System/Info", null, ct);
        return (version, priv.IsSuccessStatusCode);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct,
        bool authenticate = true)
    {
        var o = options.CurrentValue;
        if (string.IsNullOrWhiteSpace(o.BaseUrl))
            throw new IntegrationException("Jellyfin is not configured (Jellyfin:BaseUrl).");

        using var request = IntegrationHttp.Json(method, IntegrationHttp.Combine(o.BaseUrl, path), body);
        if (authenticate && !string.IsNullOrWhiteSpace(o.ApiKey))
        {
            var key = o.ApiKey.Trim();
            // Current scheme, plus the legacy header older servers (≤10.8) read.
            request.Headers.TryAddWithoutValidation("Authorization", $"MediaBrowser Token=\"{key}\"");
            request.Headers.TryAddWithoutValidation("X-Emby-Token", key);
        }

        return await httpFactory.CreateClient(IntegrationClients.Jellyfin).SendAsync(request, ct);
    }
}
