using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Core.Infrastructure;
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

    /// <summary>
    /// What Jellyfin has, keyed by TMDB id (items without a TMDB id can't be matched and are left out).
    /// Cached for a short while; throws <see cref="IntegrationException"/> when Jellyfin can't be reached.
    /// </summary>
    Task<JellyfinLibrary> GetLibraryAsync(CancellationToken ct);

    /// <summary>Link to the item's page in the Jellyfin web UI (Jellyfin:PublicUrl, else BaseUrl); null when not configured.</summary>
    string? GetWebUrl(string itemId);
}

/// <summary>
/// Snapshot of the Jellyfin library by TMDB id. Episodes are (season, episode) pairs; the item ids are
/// Jellyfin's own, for linking to the item.
/// </summary>
public sealed record JellyfinLibrary(
    IReadOnlySet<int> Movies,
    IReadOnlyDictionary<int, IReadOnlySet<(int Season, int Episode)>> Series,
    IReadOnlyDictionary<int, string> MovieItemIds,
    IReadOnlyDictionary<int, string> SeriesItemIds)
{
    public static readonly JellyfinLibrary Empty = new(
        new HashSet<int>(), new Dictionary<int, IReadOnlySet<(int, int)>>(),
        new Dictionary<int, string>(), new Dictionary<int, string>());
}

public sealed class JellyfinClient(
    IHttpClientFactory httpFactory,
    IOptionsMonitor<JellyfinOptions> options,
    IOptionsMonitor<LibraryOptions> library,
    IMemoryCache cache,
    ILogger<JellyfinClient> logger) : IJellyfinClient
{
    private const string LibraryCacheKey = "jellyfin:library";
    private const int PageSize = 1000;
    private static readonly TimeSpan LibraryCacheTime = TimeSpan.FromSeconds(45);

    private readonly SemaphoreSlim libraryLock = new(1, 1);

    public bool IsConfigured => options.CurrentValue.IsConfigured;

    public async Task<JellyfinLibrary> GetLibraryAsync(CancellationToken ct)
    {
        if (!IsConfigured)
            return JellyfinLibrary.Empty;
        if (cache.TryGetValue(LibraryCacheKey, out JellyfinLibrary? cached) && cached is not null)
            return cached;

        // One scan at a time: a page full of cards shouldn't start a dozen library walks.
        await libraryLock.WaitAsync(ct);
        try
        {
            if (cache.TryGetValue(LibraryCacheKey, out cached) && cached is not null)
                return cached;

            var snapshot = await LoadLibraryAsync(ct);
            cache.Set(LibraryCacheKey, snapshot, LibraryCacheTime);
            return snapshot;
        }
        finally
        {
            libraryLock.Release();
        }
    }

    private async Task<JellyfinLibrary> LoadLibraryAsync(CancellationToken ct)
    {
        var movies = new HashSet<int>();
        var movieItemIds = new Dictionary<int, string>();
        foreach (var item in await GetItemsAsync("Movie", "ProviderIds", ct))
        {
            if (TmdbId(item) is { } id)
            {
                movies.Add(id);
                if (item["Id"]?.GetValue<string>() is { } itemId)
                    movieItemIds.TryAdd(id, itemId);
            }
        }

        // Episodes only know their series' Jellyfin id, so map that to the series' TMDB id first.
        var byJellyfinId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var series = new Dictionary<int, HashSet<(int, int)>>();
        var seriesItemIds = new Dictionary<int, string>();
        foreach (var item in await GetItemsAsync("Series", "ProviderIds", ct))
        {
            if (TmdbId(item) is { } id && item["Id"]?.GetValue<string>() is { } jellyfinId)
            {
                byJellyfinId[jellyfinId] = id;
                seriesItemIds.TryAdd(id, jellyfinId);
                series.TryAdd(id, []);
            }
        }

        // Virtual episodes are the "missing" placeholders Jellyfin shows for episodes without a file.
        foreach (var ep in await GetItemsAsync("Episode", "", ct, "&ExcludeLocationTypes=Virtual"))
        {
            if (ep["SeriesId"]?.GetValue<string>() is not { } seriesId || !byJellyfinId.TryGetValue(seriesId, out var tmdbId))
                continue;
            if (Int(ep["ParentIndexNumber"]) is not { } season || Int(ep["IndexNumber"]) is not { } first)
                continue;

            // A file can hold several episodes (S01E01-E02); count each of them.
            var last = Math.Max(first, Int(ep["IndexNumberEnd"]) ?? first);
            for (var number = first; number <= Math.Min(last, first + 50); number++)
                series[tmdbId].Add((season, number));
        }

        return new JellyfinLibrary(
            movies,
            series.ToDictionary(kv => kv.Key, kv => (IReadOnlySet<(int Season, int Episode)>)kv.Value),
            movieItemIds,
            seriesItemIds);
    }

    public string? GetWebUrl(string itemId)
    {
        var o = options.CurrentValue;
        var root = OptionText.Clean(o.PublicUrl) ?? OptionText.Clean(o.BaseUrl);
        if (root is null || !Uri.TryCreate(root, UriKind.Absolute, out _))
            return null;
        // The details page of the item; "index.html#!/" works on old and current web clients.
        return $"{root.TrimEnd('/')}/web/index.html#!/details?id={Uri.EscapeDataString(itemId)}";
    }

    /// <summary>All items of one type, page by page.</summary>
    private async Task<List<JsonObject>> GetItemsAsync(string type, string fields, CancellationToken ct, string extraQuery = "")
    {
        var result = new List<JsonObject>();
        for (var start = 0; ; start += PageSize)
        {
            var path = $"Items?Recursive=true&IncludeItemTypes={type}&Fields={fields}&StartIndex={start}&Limit={PageSize}{extraQuery}";
            try
            {
                using var response = await SendAsync(HttpMethod.Get, path, null, ct);
                await IntegrationHttp.EnsureSuccessAsync(response, "Jellyfin", ct);
                var page = await response.Content.ReadFromJsonAsync<JsonObject>(ct);
                var items = page?["Items"]?.AsArray().OfType<JsonObject>().ToList() ?? [];
                result.AddRange(items);
                if (items.Count < PageSize)
                    return result;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                throw new IntegrationException("Jellyfin sent an unexpected response for the library listing.", inner: ex);
            }
        }
    }

    private static int? TmdbId(JsonObject item)
    {
        if (item["ProviderIds"] is not JsonObject ids)
            return null;
        foreach (var (key, value) in ids)
            if (key.Equals("Tmdb", StringComparison.OrdinalIgnoreCase) && int.TryParse(value?.ToString(), out var id) && id > 0)
                return id;
        return null;
    }

    private static int? Int(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;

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
        catch (Exception ex) when (ex.IsNotCancelledBy(ct))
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
        if (authenticate && o.Key is { } key)
        {
            // Current scheme, plus the legacy header older servers (≤10.8) read.
            request.Headers.TryAddWithoutValidation("Authorization", $"MediaBrowser Token=\"{key}\"");
            request.Headers.TryAddWithoutValidation("X-Emby-Token", key);
        }

        return await httpFactory.CreateClient(IntegrationClients.Jellyfin).SendAsync(request, ct);
    }
}
