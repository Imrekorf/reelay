using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Integrations.Http;
using Reelay.Integrations.Options;

namespace Reelay.Integrations.Tmdb;

public interface ITmdbClient
{
    bool IsConfigured { get; }
    Task<IReadOnlyList<TmdbSearchItem>> SearchMultiAsync(string query, CancellationToken ct);
    Task<IReadOnlyList<TmdbSearchItem>> SearchMovieAsync(string query, int? year, CancellationToken ct);
    Task<IReadOnlyList<TmdbSearchItem>> SearchTvAsync(string query, int? year, CancellationToken ct);
    Task<TmdbFindResult?> FindByImdbIdAsync(string imdbId, CancellationToken ct);

    /// <summary>With external ids. Null when TMDB doesn't know the id.</summary>
    Task<TmdbMovie?> GetMovieAsync(int id, CancellationToken ct);

    /// <summary>With external ids (IMDb, TVDB). Null when TMDB doesn't know the id.</summary>
    Task<TmdbTv?> GetTvAsync(int id, CancellationToken ct);

    Task<TmdbSeason?> GetSeasonAsync(int tvId, int season, CancellationToken ct);
    Task<TmdbConfiguration?> GetConfigurationAsync(CancellationToken ct);

    /// <summary>Trending movies and TV ("day" or "week").</summary>
    Task<IReadOnlyList<TmdbSearchItem>> GetTrendingAsync(string window, CancellationToken ct);

    /// <summary><paramref name="type"/> is "movie" or "tv".</summary>
    Task<IReadOnlyList<TmdbSearchItem>> GetPopularAsync(string type, int page, CancellationToken ct);

    /// <summary><paramref name="type"/> is "movie" or "tv".</summary>
    Task<IReadOnlyList<TmdbGenre>> GetGenresAsync(string type, CancellationToken ct);

    /// <summary>
    /// Titles that have ALL the genres (none = any), ordered by <paramref name="sortBy"/> (TMDB sort_by, e.g.
    /// "popularity.desc"); <paramref name="minVotes"/> &gt; 0 drops titles with fewer votes. <paramref name="from"/> and
    /// <paramref name="to"/> bound the release date (movies) or first air date (TV), both inclusive.
    /// <paramref name="type"/> is "movie" or "tv".
    /// </summary>
    Task<IReadOnlyList<TmdbSearchItem>> DiscoverAsync(
        string type, IReadOnlyList<int> genreIds, string sortBy, int minVotes, DateOnly? from, DateOnly? to, int page, CancellationToken ct);
}

/// <summary>
/// TMDB v3. Authenticates with the bearer token (or api_key), sends the configured language, and waits
/// out 429 responses (Retry-After) a few times before giving up.
/// </summary>
public sealed class TmdbClient(
    IHttpClientFactory httpFactory,
    IOptionsMonitor<TmdbOptions> options,
    ILogger<TmdbClient> logger) : ITmdbClient
{
    private const int MaxRateLimitRetries = 3;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(10);

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public bool IsConfigured => options.CurrentValue.IsConfigured;

    public async Task<IReadOnlyList<TmdbSearchItem>> SearchMultiAsync(string query, CancellationToken ct) =>
        (await GetAsync<TmdbSearchPage>("search/multi", ct, ("query", query), ("include_adult", "false")))?.Results ?? [];

    public async Task<IReadOnlyList<TmdbSearchItem>> SearchMovieAsync(string query, int? year, CancellationToken ct)
    {
        var page = await GetAsync<TmdbSearchPage>("search/movie", ct, ("query", query), ("year", year?.ToString()));
        foreach (var item in page?.Results ?? [])
            item.MediaType = "movie";
        return page?.Results ?? [];
    }

    public async Task<IReadOnlyList<TmdbSearchItem>> SearchTvAsync(string query, int? year, CancellationToken ct)
    {
        var page = await GetAsync<TmdbSearchPage>("search/tv", ct, ("query", query), ("first_air_date_year", year?.ToString()));
        foreach (var item in page?.Results ?? [])
            item.MediaType = "tv";
        return page?.Results ?? [];
    }

    public Task<TmdbFindResult?> FindByImdbIdAsync(string imdbId, CancellationToken ct) =>
        GetAsync<TmdbFindResult>($"find/{Uri.EscapeDataString(imdbId)}", ct, ("external_source", "imdb_id"));

    public Task<TmdbMovie?> GetMovieAsync(int id, CancellationToken ct) =>
        GetAsync<TmdbMovie>($"movie/{id}", ct, ("append_to_response", "external_ids"));

    public Task<TmdbTv?> GetTvAsync(int id, CancellationToken ct) =>
        GetAsync<TmdbTv>($"tv/{id}", ct, ("append_to_response", "external_ids"));

    public Task<TmdbSeason?> GetSeasonAsync(int tvId, int season, CancellationToken ct) =>
        GetAsync<TmdbSeason>($"tv/{tvId}/season/{season}", ct);

    public Task<TmdbConfiguration?> GetConfigurationAsync(CancellationToken ct) =>
        GetAsync<TmdbConfiguration>("configuration", ct);

    public async Task<IReadOnlyList<TmdbSearchItem>> GetTrendingAsync(string window, CancellationToken ct) =>
        (await GetAsync<TmdbSearchPage>($"trending/all/{Uri.EscapeDataString(window)}", ct))?.Results ?? [];

    public async Task<IReadOnlyList<TmdbSearchItem>> GetPopularAsync(string type, int page, CancellationToken ct) =>
        await ListAsync(type, $"{type}/popular", ct, ("page", page.ToString())) ;

    public async Task<IReadOnlyList<TmdbGenre>> GetGenresAsync(string type, CancellationToken ct) =>
        (await GetAsync<TmdbGenreList>($"genre/{type}/list", ct))?.Genres ?? [];

    // with_genres: a comma means AND (a pipe would mean OR).
    public Task<IReadOnlyList<TmdbSearchItem>> DiscoverAsync(
        string type, IReadOnlyList<int> genreIds, string sortBy, int minVotes, DateOnly? from, DateOnly? to, int page, CancellationToken ct)
    {
        // TMDB names the date field differently for movies and TV.
        var dateField = type == "movie" ? "primary_release_date" : "first_air_date";
        return ListAsync(type, $"discover/{type}", ct,
            ("with_genres", genreIds.Count > 0 ? string.Join(',', genreIds) : null),
            ("sort_by", sortBy),
            ("vote_count.gte", minVotes > 0 ? minVotes.ToString() : null),
            ($"{dateField}.gte", from?.ToString("yyyy-MM-dd")),
            ($"{dateField}.lte", to?.ToString("yyyy-MM-dd")),
            ("include_adult", "false"),
            ("page", page.ToString()));
    }

    /// <summary>List endpoints (popular, discover) leave out media_type; it is filled from <paramref name="type"/>.</summary>
    private async Task<IReadOnlyList<TmdbSearchItem>> ListAsync(string type, string path, CancellationToken ct, params (string Key, string? Value)[] query)
    {
        var page = await GetAsync<TmdbSearchPage>(path, ct, query);
        foreach (var item in page?.Results ?? [])
            item.MediaType = type;
        return page?.Results ?? [];
    }

    /// <summary>Null on 404; <see cref="IntegrationException"/> when not configured or on other failures.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken ct, params (string Key, string? Value)[] query)
        where T : class
    {
        var o = options.CurrentValue;
        if (!o.IsConfigured)
            throw new IntegrationException("TMDB is not configured (Tmdb:BearerToken or Tmdb:ApiKey).");

        var useBearer = o.Bearer is not null;
        var parts = query.ToList();
        if (!string.IsNullOrWhiteSpace(o.Language))
            parts.Add(("language", o.Language));
        if (!useBearer)
            parts.Add(("api_key", o.Key));
        var uri = IntegrationHttp.Combine(o.BaseUrl, path + IntegrationHttp.BuildQuery([.. parts]));

        var http = httpFactory.CreateClient(IntegrationClients.Tmdb);
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (useBearer)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", o.Bearer);

            using var response = await http.SendAsync(request, ct);

            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < MaxRateLimitRetries)
            {
                var delay = RetryDelay(response, attempt);
                logger.LogDebug("TMDB rate limit hit for {Path}; retrying in {Delay}.", path, delay);
                await Task.Delay(delay, ct);
                continue;
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;

            await IntegrationHttp.EnsureSuccessAsync(response, "TMDB", ct);
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            return await JsonSerializer.DeserializeAsync<T>(stream, Json, ct);
        }
    }

    internal static TimeSpan RetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        var delay = retryAfter?.Delta
                    ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null)
                    ?? TimeSpan.FromSeconds(1 << attempt);
        if (delay < TimeSpan.Zero)
            delay = TimeSpan.Zero;
        return delay > MaxRetryDelay ? MaxRetryDelay : delay;
    }
}
