using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Reelay.Integrations.Http;
using Reelay.Integrations.Options;

namespace Reelay.Integrations.Arr;

/// <summary>The part of the v3 API Radarr and Sonarr share.</summary>
public interface IArrClient
{
    /// <summary>"Radarr" / "Sonarr", for logs.</summary>
    string Name { get; }

    bool IsConfigured { get; }

    /// <summary>Root folder for new titles from the options (may be empty).</summary>
    string? RootFolderPath { get; }

    /// <summary>Quality profile for added titles (0 = first profile).</summary>
    int QualityProfileId { get; }

    /// <summary>Monitor added titles.</summary>
    bool Monitored { get; }

    /// <summary>Starts a DownloadedMoviesScan/DownloadedEpisodesScan of <paramref name="arrFolder"/> with importMode Move.</summary>
    Task<ArrCommand> ImportFolderAsync(string arrFolder, CancellationToken ct);

    /// <summary>Null when the command is unknown (old commands are dropped).</summary>
    Task<ArrCommand?> GetCommandAsync(int id, CancellationToken ct);

    /// <summary>RescanMovie/RescanSeries for one title (after a direct move into its folder).</summary>
    Task<ArrCommand> RescanAsync(int titleId, CancellationToken ct);

    /// <summary>Version string from api/v3/system/status.</summary>
    Task<string?> GetVersionAsync(CancellationToken ct);
}

public interface IRadarrClient : IArrClient
{
    Task<ArrTitle?> GetMovieAsync(int tmdbId, CancellationToken ct);

    /// <summary>Adds the movie without a search. Null when Radarr can't find the TMDB id.</summary>
    Task<ArrTitle?> AddMovieAsync(ArrAddRequest request, CancellationToken ct);
}

public interface ISonarrClient : IArrClient
{
    /// <summary>By TVDB id when known (server-side filter), otherwise by TMDB id over the series list.</summary>
    Task<ArrTitle?> GetSeriesAsync(int tmdbId, int? tvdbId, CancellationToken ct);

    /// <summary>Adds the series without a search and waits for its episode list. Null when Sonarr can't find it.</summary>
    Task<ArrTitle?> AddSeriesAsync(ArrAddRequest request, CancellationToken ct);

    Task<ArrEpisode?> GetEpisodeAsync(int seriesId, int season, int episode, CancellationToken ct);

    /// <summary>Every episode of the series; FilePath may be null for an episode that has a file.</summary>
    Task<IReadOnlyList<ArrEpisode>> GetEpisodesAsync(int seriesId, CancellationToken ct);
}

public abstract class ArrClientBase(IHttpClientFactory httpFactory, string clientName)
{
    protected abstract ArrOptions Options { get; }
    public abstract string Name { get; }
    protected abstract string ScanCommand { get; }
    protected abstract string RescanCommand { get; }
    protected abstract string RescanIdProperty { get; }

    public bool IsConfigured => Options.IsConfigured;
    public string? RootFolderPath => Options.RootFolderPath;
    public int QualityProfileId => Options.QualityProfileId;
    public bool Monitored => Options.Monitored;

    // Move (not Auto, which may copy/hardlink) so the import folder ends up empty.
    public Task<ArrCommand> ImportFolderAsync(string arrFolder, CancellationToken ct) =>
        StartCommandAsync(new JsonObject { ["name"] = ScanCommand, ["path"] = arrFolder, ["importMode"] = "Move" }, ct);

    public async Task<ArrCommand?> GetCommandAsync(int id, CancellationToken ct) =>
        ToCommand(await SendAsync<JsonObject>(HttpMethod.Get, $"api/v3/command/{id}", null, ct, nullOn404: true));

    public Task<ArrCommand> RescanAsync(int titleId, CancellationToken ct) =>
        StartCommandAsync(new JsonObject { ["name"] = RescanCommand, [RescanIdProperty] = titleId }, ct);

    public async Task<string?> GetVersionAsync(CancellationToken ct) =>
        (await SendAsync<JsonObject>(HttpMethod.Get, "api/v3/system/status", null, ct))?["version"]?.GetValue<string>();

    private async Task<ArrCommand> StartCommandAsync(JsonObject body, CancellationToken ct) =>
        ToCommand(await SendAsync<JsonObject>(HttpMethod.Post, "api/v3/command", body, ct))
        ?? throw new IntegrationException($"{Name} returned an empty answer for {body["name"]}.");

    /// <summary>
    /// Completes a lookup result with the shared add fields and POSTs it to <c>api/v3/{resource}</c>. A 400 for a
    /// title someone added meanwhile ("has already been added") returns that title.
    /// </summary>
    protected async Task<ArrTitle?> AddTitleAsync(string resource, JsonObject title, ArrAddRequest request,
        Func<JsonObject, ArrTitle> toTitle, Func<Task<ArrTitle?>> findExisting, CancellationToken ct)
    {
        var rootFolder = await EnsureRootFolderAsync(request.RootFolderPath, ct);
        title["rootFolderPath"] = rootFolder;
        if (request.FolderName is null)
            title.Remove("path"); // Radarr/Sonarr name the folder themselves
        else
            title["path"] = CombineArrPath(rootFolder, request.FolderName);
        title["qualityProfileId"] = await ResolveQualityProfileAsync(request.QualityProfileId, ct);
        title["monitored"] = request.Monitored;

        using var response = await SendRawAsync(HttpMethod.Post, $"api/v3/{resource}", title, ct);
        if (response.IsSuccessStatusCode)
            return await response.Content.ReadFromJsonAsync<JsonObject>(IntegrationHttp.Web, ct) is { } created ? toTitle(created) : null;
        if (response.StatusCode == HttpStatusCode.BadRequest && await findExisting() is { } existing)
            return existing;

        await IntegrationHttp.EnsureSuccessAsync(response, Name, ct);
        return null;
    }

    /// <summary>Joins with the separator the root folder uses (Radarr/Sonarr may run on Windows).</summary>
    private static string CombineArrPath(string root, string folder)
    {
        var separator = root.Contains('/') || !root.Contains('\\') ? '/' : '\\';
        return root.TrimEnd('/', '\\') + separator + folder;
    }

    /// <summary>The root folder (added when Radarr/Sonarr don't have it); titles can only be added below a known one.</summary>
    private async Task<string> EnsureRootFolderAsync(string path, CancellationToken ct)
    {
        static string Normalize(string p) => p.Replace('\\', '/').TrimEnd('/').ToLowerInvariant();

        var folders = await SendAsync<JsonArray>(HttpMethod.Get, "api/v3/rootfolder", null, ct) ?? [];
        var existing = folders.Select(f => f?["path"]?.GetValue<string>())
            .FirstOrDefault(p => p is not null && Normalize(p) == Normalize(path));
        if (existing is not null)
            return existing;

        await SendAsync<JsonObject>(HttpMethod.Post, "api/v3/rootfolder", new { path }, ct);
        return path;
    }

    private async Task<int> ResolveQualityProfileAsync(int wanted, CancellationToken ct)
    {
        var profiles = await SendAsync<JsonArray>(HttpMethod.Get, "api/v3/qualityprofile", null, ct) ?? [];
        var ids = profiles.Select(p => p?["id"]?.GetValue<int>()).OfType<int>().ToList();
        if (ids.Count == 0)
            throw new IntegrationException($"{Name} has no quality profile to add the title with.");
        return ids.Contains(wanted) ? wanted : ids[0];
    }

    /// <summary>Sends a request to the currently configured instance.</summary>
    protected async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct, bool nullOn404 = false)
        where T : class
    {
        using var response = await SendRawAsync(method, path, body, ct);
        if (nullOn404 && response.StatusCode == HttpStatusCode.NotFound)
            return null;

        await IntegrationHttp.EnsureSuccessAsync(response, Name, ct);
        if (response.Content.Headers.ContentLength == 0)
            return null;
        return await response.Content.ReadFromJsonAsync<T>(IntegrationHttp.Web, ct);
    }

    protected async Task<HttpResponseMessage> SendRawAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var o = Options;
        if (!o.IsConfigured)
            throw new IntegrationException($"{Name} is not configured ({Name}:BaseUrl, {Name}:ApiKey).");

        using var request = IntegrationHttp.Json(method, IntegrationHttp.Combine(o.BaseUrl!, path), body);
        request.Headers.Add("X-Api-Key", o.Key);
        return await httpFactory.CreateClient(clientName).SendAsync(request, ct);
    }

    protected static ArrCommand? ToCommand(JsonObject? json) => json is null
        ? null
        : new ArrCommand(json["id"]?.GetValue<int>() ?? 0, json["status"]?.GetValue<string>() ?? "unknown",
            json["message"]?.GetValue<string>());

    protected static int? Int(JsonNode? node) => node is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
    protected static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

public sealed class RadarrClient(IHttpClientFactory httpFactory, IOptionsMonitor<RadarrOptions> options)
    : ArrClientBase(httpFactory, IntegrationClients.Radarr), IRadarrClient
{
    protected override ArrOptions Options => options.CurrentValue;
    public override string Name => "Radarr";
    protected override string ScanCommand => "DownloadedMoviesScan";
    protected override string RescanCommand => "RescanMovie";
    protected override string RescanIdProperty => "movieId";

    public async Task<ArrTitle?> GetMovieAsync(int tmdbId, CancellationToken ct)
    {
        var movies = await SendAsync<JsonArray>(HttpMethod.Get, $"api/v3/movie?tmdbId={tmdbId}", null, ct) ?? [];
        return movies.OfType<JsonObject>().Where(m => Int(m["tmdbId"]) == tmdbId).Select(ToTitle).FirstOrDefault();
    }

    public async Task<ArrTitle?> AddMovieAsync(ArrAddRequest request, CancellationToken ct)
    {
        var movie = await SendAsync<JsonObject>(HttpMethod.Get, $"api/v3/movie/lookup/tmdb?tmdbId={request.TmdbId}", null, ct, nullOn404: true);
        if (movie is null || movie.Count == 0)
            return null;

        movie["minimumAvailability"] = "announced";
        movie["addOptions"] = new JsonObject
        {
            ["monitor"] = request.Monitored ? "movieOnly" : "none",
            ["searchForMovie"] = false,
        };
        return await AddTitleAsync("movie", movie, request, ToTitle, () => GetMovieAsync(request.TmdbId, ct), ct);
    }

    private static ArrTitle ToTitle(JsonObject m) => new(
        Int(m["id"]) ?? 0,
        Int(m["tmdbId"]) ?? 0,
        Str(m["path"]) ?? string.Empty,
        Str(m["movieFile"]?["path"]),
        Int(m["movieFile"]?["id"]));
}

public sealed class SonarrClient(IHttpClientFactory httpFactory, IOptionsMonitor<SonarrOptions> options)
    : ArrClientBase(httpFactory, IntegrationClients.Sonarr), ISonarrClient
{
    internal TimeSpan EpisodeListWait { get; init; } = TimeSpan.FromSeconds(60);

    protected override ArrOptions Options => options.CurrentValue;
    public override string Name => "Sonarr";
    protected override string ScanCommand => "DownloadedEpisodesScan";
    protected override string RescanCommand => "RescanSeries";
    protected override string RescanIdProperty => "seriesId";

    public async Task<ArrTitle?> GetSeriesAsync(int tmdbId, int? tvdbId, CancellationToken ct)
    {
        if (tvdbId is > 0)
        {
            var byTvdb = await SendAsync<JsonArray>(HttpMethod.Get, $"api/v3/series?tvdbId={tvdbId}", null, ct) ?? [];
            if (byTvdb.OfType<JsonObject>().FirstOrDefault(s => Int(s["tvdbId"]) == tvdbId) is { } match)
                return ToTitle(match);
        }

        // Sonarr can't filter by TMDB id; the series list is small enough.
        var all = await SendAsync<JsonArray>(HttpMethod.Get, "api/v3/series", null, ct) ?? [];
        return all.OfType<JsonObject>().Where(s => Int(s["tmdbId"]) == tmdbId).Select(ToTitle).FirstOrDefault();
    }

    public async Task<ArrTitle?> AddSeriesAsync(ArrAddRequest request, CancellationToken ct)
    {
        var series = await LookUpAsync(request, ct);
        if (series is null)
            return null;

        if ((Int(series["tvdbId"]) ?? 0) <= 0)
            throw new IntegrationException("Sonarr only adds series with a TVDB id, and this one has none.");

        series["seasonFolder"] = true;
        series["addOptions"] = new JsonObject
        {
            ["monitor"] = request.Monitored ? "all" : "none",
            ["searchForMissingEpisodes"] = false,
            ["searchForCutoffUnmetEpisodes"] = false,
        };
        var title = await AddTitleAsync("series", series, request, ToTitle, () => GetSeriesAsync(request.TmdbId, request.TvdbId, ct), ct);
        if (title is not null)
            await WaitForEpisodeListAsync(title.Id, ct);
        return title;
    }

    /// <summary>Sonarr loads the episode list after an add; an import before that has nothing to link to.</summary>
    private async Task WaitForEpisodeListAsync(int seriesId, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + EpisodeListWait;
        while (DateTime.UtcNow < deadline)
        {
            var episodes = await SendAsync<JsonArray>(HttpMethod.Get, $"api/v3/episode?seriesId={seriesId}", null, ct);
            if (episodes is { Count: > 0 })
                return;
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    public async Task<ArrEpisode?> GetEpisodeAsync(int seriesId, int season, int episode, CancellationToken ct)
    {
        var match = (await QueryEpisodesAsync($"seriesId={seriesId}&seasonNumber={season}", ct))
            .FirstOrDefault(e => e.Season == season && e.Episode == episode);
        if (match is not { FileId: { } fileId, FilePath: null })
            return match;

        var file = await SendAsync<JsonObject>(HttpMethod.Get, $"api/v3/episodefile/{fileId}", null, ct, nullOn404: true);
        return match with { FilePath = Str(file?["path"]) };
    }

    public Task<IReadOnlyList<ArrEpisode>> GetEpisodesAsync(int seriesId, CancellationToken ct) =>
        QueryEpisodesAsync($"seriesId={seriesId}", ct);

    private async Task<IReadOnlyList<ArrEpisode>> QueryEpisodesAsync(string query, CancellationToken ct)
    {
        var episodes = await SendAsync<JsonArray>(HttpMethod.Get, $"api/v3/episode?{query}&includeEpisodeFile=true", null, ct) ?? [];
        return episodes.OfType<JsonObject>().Select(ToEpisode).ToList();
    }

    private static ArrEpisode ToEpisode(JsonObject e) => new(
        Int(e["id"]) ?? 0,
        Int(e["seasonNumber"]) ?? 0,
        Int(e["episodeNumber"]) ?? 0,
        Int(e["episodeFileId"]) is > 0 and var id ? id : null,
        Str(e["episodeFile"]?["path"]));

    /// <summary>Lookup by tvdb:, then tmdb:, then title (older Sonarr versions don't know "tmdb:").</summary>
    private async Task<JsonObject?> LookUpAsync(ArrAddRequest request, CancellationToken ct)
    {
        foreach (var term in LookupTerms(request))
        {
            var results = await SendAsync<JsonArray>(HttpMethod.Get,
                $"api/v3/series/lookup?term={Uri.EscapeDataString(term)}", null, ct) ?? [];
            var match = results.OfType<JsonObject>().FirstOrDefault(s =>
                Int(s["tmdbId"]) == request.TmdbId || (request.TvdbId is > 0 && Int(s["tvdbId"]) == request.TvdbId));
            if (match is not null)
                return match;
        }

        return null;
    }

    private static IEnumerable<string> LookupTerms(ArrAddRequest request)
    {
        if (request.TvdbId is > 0)
            yield return $"tvdb:{request.TvdbId}";
        yield return $"tmdb:{request.TmdbId}";
        if (!string.IsNullOrWhiteSpace(request.Title))
            yield return request.Title;
    }

    private static ArrTitle ToTitle(JsonObject s) => new(Int(s["id"]) ?? 0, Int(s["tmdbId"]) ?? 0, Str(s["path"]) ?? string.Empty);
}
