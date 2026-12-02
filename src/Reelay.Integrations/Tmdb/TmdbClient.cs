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

    /// <summary>Null on 404; <see cref="IntegrationException"/> when not configured or on other failures.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken ct, params (string Key, string? Value)[] query)
        where T : class
    {
        var o = options.CurrentValue;
        if (!o.IsConfigured)
            throw new IntegrationException("TMDB is not configured (Tmdb:BearerToken or Tmdb:ApiKey).");

        var useBearer = !string.IsNullOrWhiteSpace(o.BearerToken);
        var parts = query.ToList();
        if (!string.IsNullOrWhiteSpace(o.Language))
            parts.Add(("language", o.Language));
        if (!useBearer)
            parts.Add(("api_key", o.ApiKey));
        var uri = IntegrationHttp.Combine(o.BaseUrl, path + IntegrationHttp.BuildQuery([.. parts]));

        var http = httpFactory.CreateClient(IntegrationClients.Tmdb);
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (useBearer)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", o.BearerToken!.Trim());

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
