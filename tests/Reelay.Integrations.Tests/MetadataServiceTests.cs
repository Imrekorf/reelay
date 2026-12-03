using System.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reelay.Contracts;
using Reelay.Core.Options;
using Reelay.Integrations.Metadata;
using Reelay.Integrations.Omdb;
using Reelay.Integrations.Options;
using Reelay.Integrations.Tmdb;
using Reelay.Providers.Abstractions;

namespace Reelay.Integrations.Tests;

public class MetadataServiceTests
{
    private const string Multi = """
        {"page":1,"results":[
          {"id":603,"media_type":"movie","title":"The Matrix","overview":"Neo.","release_date":"1999-03-31","poster_path":"/m.jpg","vote_average":8.217,"vote_count":26000},
          {"id":6384,"media_type":"person","name":"Keanu Reeves"},
          {"id":1399,"media_type":"tv","name":"Matrix TV","first_air_date":"","poster_path":null,"vote_average":0,"vote_count":0}
        ]}
        """;

    private const string Find = """
        {"movie_results":[{"id":603,"title":"The Matrix","release_date":"1999-03-31","vote_average":8.2,"vote_count":10}],
         "tv_results":[],"tv_episode_results":[]}
        """;

    private const string EmptyFind = """{"movie_results":[],"tv_results":[],"tv_episode_results":[]}""";

    private const string Tv = """
        {"id":125988,"name":"Silo","overview":"x","first_air_date":"2023-05-04","poster_path":"/p.jpg","backdrop_path":"/b.jpg",
         "episode_run_time":[],"vote_average":8.1,"vote_count":900,"genres":[{"id":1,"name":"Drama"},{"id":2,"name":"Sci-Fi"}],
         "seasons":[{"season_number":0,"name":"Specials","episode_count":1},{"season_number":1,"name":"Season 1","episode_count":2},
                    {"season_number":2,"name":"Season 2","episode_count":2}],
         "external_ids":{"imdb_id":"tt14688458","tvdb_id":403245}}
        """;

    private static string Season(int n, params (int Ep, string? Air, int? Runtime)[] eps) =>
        $$"""{"season_number":{{n}},"name":"Season {{n}}","episodes":[{{string.Join(",", eps.Select(e =>
            $$"""{"season_number":{{n}},"episode_number":{{e.Ep}},"name":"E{{e.Ep}}","air_date":{{(e.Air is null ? "null" : $"\"{e.Air}\"")}},"runtime":{{(e.Runtime?.ToString() ?? "null")}}}"""))}}]}""";

    private static (MetadataService Service, FakeHttp Http) Create(Func<HttpRequestMessage, HttpResponseMessage?> tmdb,
        Func<HttpRequestMessage, HttpResponseMessage?>? omdb = null, string? omdbKey = null)
    {
        var http = new FakeHttp((r, _) => r.RequestUri!.Host.Contains("omdb") ? omdb?.Invoke(r) : tmdb(r));
        var tmdbOptions = TestOptions.Of(new TmdbOptions { BearerToken = "token" });
        var service = new MetadataService(
            new TmdbClient(http, tmdbOptions, NullLogger<TmdbClient>.Instance),
            new OmdbClient(http, TestOptions.Of(new OmdbOptions { ApiKey = omdbKey })),
            new MemoryCache(new MemoryCacheOptions()),
            tmdbOptions,
            TestOptions.Of(new SearchOptions { MaxResults = 20 }),
            NullLogger<MetadataService>.Instance,
            new FakeTimeProvider(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero)));
        return (service, http);
    }

    private static string Path(HttpRequestMessage r) => r.RequestUri!.AbsolutePath;

    [Theory]
    [InlineData("tt0133093", "tt0133093")]
    [InlineData("TT0133093", "tt0133093")]
    [InlineData("https://www.imdb.com/title/tt0133093/", "tt0133093")]
    [InlineData("https://m.imdb.com/title/tt0133093/?ref_=x", "tt0133093")]
    [InlineData("the matrix", null)]
    [InlineData("tt12", null)]
    [InlineData("tt0133093 matrix", null)]
    [InlineData("Attt0133093", null)]
    public void TryGetImdbId(string query, string? expected) => Assert.Equal(expected, MetadataService.TryGetImdbId(query));

    [Fact]
    public async Task TitleSearch_UsesMultiSearch_MoviesAndTvOnly()
    {
        var (service, http) = Create(r => Path(r).EndsWith("/search/multi") ? FakeHttp.Json(Multi) : null);

        var results = await service.SearchAsync("matrix", default);

        Assert.Equal(2, results.Count);
        var movie = results[0];
        Assert.Equal(new SearchResultDto(MediaKindDto.Movie, 603, null, "The Matrix", "Neo.", new DateOnly(1999, 3, 31),
            "https://image.tmdb.org/t/p/w500/m.jpg", 8.2), movie);
        Assert.Equal(MediaKindDto.Tv, results[1].Kind);
        Assert.Null(results[1].ReleaseDate);
        Assert.Null(results[1].Rating);

        var request = Assert.Single(http.Requests);
        Assert.Equal("Bearer token", request.Headers["Authorization"]);
        Assert.Contains("query=matrix", request.Url.Query);
        Assert.Contains("language=en-US", request.Url.Query);
    }

    [Fact]
    public async Task ImdbId_UsesTmdbFind_NotTextSearch()
    {
        var (service, http) = Create(r => Path(r).EndsWith("/find/tt0133093") ? FakeHttp.Json(Find) : null);

        var result = Assert.Single(await service.SearchAsync("https://www.imdb.com/title/tt0133093/", default));

        Assert.Equal((MediaKindDto.Movie, 603, "tt0133093"), (result.Kind, result.TmdbId, result.ImdbId));
        Assert.Contains("external_source=imdb_id", Assert.Single(http.Requests).Url.Query);
    }

    [Fact]
    public async Task ImdbId_UnknownToTmdb_FallsBackToOmdbTitleAndYear()
    {
        var (service, http) = Create(
            r => Path(r) switch
            {
                var p when p.EndsWith("/find/tt9999999") => FakeHttp.Json(EmptyFind),
                var p when p.EndsWith("/search/movie") => FakeHttp.Json("""{"results":[{"id":42,"title":"Obscure","release_date":"2020-01-01"}]}"""),
                _ => null,
            },
            omdb: _ => FakeHttp.Json("""{"Title":"Obscure","Year":"2020","Type":"movie","imdbID":"tt9999999","imdbRating":"7.1","Response":"True"}"""),
            omdbKey: "k");

        var result = Assert.Single(await service.SearchAsync("tt9999999", default));

        Assert.Equal((42, "tt9999999", 7.1), (result.TmdbId, result.ImdbId, result.Rating));
        var search = Assert.Single(http.To("/search/movie"));
        Assert.Contains("query=Obscure", search.Url.Query);
        Assert.Contains("year=2020", search.Url.Query);
    }

    [Theory]
    [InlineData("abc123", "abc123")]
    [InlineData(" http://www.omdbapi.com/?i=tt3896198&apikey=abc123 ", "abc123")]
    [InlineData("https://www.omdbapi.com/?apikey=abc123&i=tt3896198", "abc123")]
    [InlineData("http://www.omdbapi.com/?i=tt3896198", null)]
    [InlineData(null, null)]
    public void OmdbKey_AcceptsKeyOrEmailLink(string? apiKey, string? expected) =>
        Assert.Equal(expected, new OmdbOptions { ApiKey = apiKey }.Key);

    [Fact]
    public async Task Omdb_WithEmailLinkAsKey_SendsOnlyTheKey()
    {
        var (service, http) = Create(
            r => Path(r).EndsWith("/find/tt9999999") ? FakeHttp.Json(EmptyFind) : FakeHttp.Json("""{"results":[]}"""),
            omdb: _ => FakeHttp.Json("""{"Title":"Obscure","Year":"2020","Type":"movie","imdbID":"tt9999999","Response":"True"}"""),
            omdbKey: "http://www.omdbapi.com/?i=tt3896198&apikey=abc123");

        await service.SearchAsync("tt9999999", default);

        var query = Assert.Single(http.Requests, r => r.Url.Host.Contains("omdb")).Url.Query;
        Assert.Equal("?i=tt9999999&apikey=abc123", query);
    }

    [Fact]
    public async Task ImdbId_WithoutOmdb_ReturnsNothing()
    {
        var (service, _) = Create(r => FakeHttp.Json(EmptyFind));
        Assert.Empty(await service.SearchAsync("tt9999999", default));
    }

    [Fact]
    public async Task TvDetails_MapsSeasonsEpisodesAiredRuntimeAndIds()
    {
        var (service, http) = Create(r => Path(r) switch
        {
            var p when p.EndsWith("/tv/125988") => FakeHttp.Json(Tv),
            var p when p.EndsWith("/season/0") => FakeHttp.Json(Season(0, (1, "2023-01-01", 10))),
            var p when p.EndsWith("/season/1") => FakeHttp.Json(Season(1, (2, "2023-05-11", 50), (1, "2023-05-04", 58))),
            var p when p.EndsWith("/season/2") => FakeHttp.Json(Season(2, (1, "2025-01-15", 45), (2, "2025-01-22", null))),
            _ => null,
        });

        var details = await service.GetDetailsAsync(MediaKind.Tv, 125988, default);

        Assert.NotNull(details);
        Assert.Equal("tt14688458", details.ImdbId);
        Assert.Equal(["Drama", "Sci-Fi"], details.Genres);
        Assert.Equal("https://image.tmdb.org/t/p/w1280/b.jpg", details.BackdropUrl);
        Assert.Equal(new DateOnly(2023, 5, 4), details.ReleaseDate);
        Assert.Equal(2, details.SeasonCount);      // specials not counted
        Assert.Equal(4, details.EpisodeCount);
        Assert.Equal([0, 1, 2], details.Seasons.Select(s => s.Season));
        Assert.Equal(50, details.RuntimeMinutes);  // median of 45, 50, 58 (episode_run_time empty, specials ignored)

        var s1 = details.Seasons[1];
        Assert.Equal([1, 2], s1.Episodes.Select(e => e.Episode)); // sorted
        Assert.Equal(new EpisodeDto(1, 1, "E1", new DateOnly(2023, 5, 4), 58, true), s1.Episodes[0]);

        var s2 = details.Seasons[2];
        Assert.True(s2.Episodes[0].Aired);   // airs today
        Assert.False(s2.Episodes[1].Aired);  // next week
        Assert.Null(s2.Episodes[1].RuntimeMinutes);

        Assert.Contains("append_to_response=external_ids", Assert.Single(http.To("/tv/125988?")).Url.Query);
    }

    [Fact]
    public async Task Details_AreCached()
    {
        var (service, http) = Create(r => Path(r).EndsWith("/movie/603")
            ? FakeHttp.Json("""{"id":603,"title":"The Matrix","runtime":136,"imdb_id":"tt0133093","genres":[{"id":1,"name":"Action"}],"release_date":"1999-03-31"}""")
            : null);

        var first = await service.GetDetailsAsync(MediaKind.Movie, 603, default);
        var second = await service.GetDetailsAsync(MediaKind.Movie, 603, default);

        Assert.Same(first, second);
        Assert.Single(http.Requests);
        Assert.Equal((136, "tt0133093", 0, MediaKindDto.Movie), (first!.RuntimeMinutes, first.ImdbId, first.SeasonCount, first.Kind));
    }

    [Fact]
    public async Task Details_Unknown_IsNull()
    {
        var (service, _) = Create(_ => null);
        Assert.Null(await service.GetDetailsAsync(MediaKind.Movie, 1, default));
    }

    [Fact]
    public async Task Tmdb_RateLimit_IsRetriedAfterRetryAfter()
    {
        var calls = 0;
        var (service, http) = Create(_ =>
        {
            if (++calls == 1)
            {
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                return limited;
            }
            return FakeHttp.Json(Multi);
        });

        Assert.Equal(2, (await service.SearchAsync("matrix", default)).Count);
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task Tmdb_ApiKey_IsSentAsQueryParameter()
    {
        var http = new FakeHttp((_, _) => FakeHttp.Json(Multi));
        var client = new TmdbClient(http, TestOptions.Of(new TmdbOptions { ApiKey = "v3key" }), NullLogger<TmdbClient>.Instance);

        await client.SearchMultiAsync("x", default);

        var request = Assert.Single(http.Requests);
        Assert.Contains("api_key=v3key", request.Url.Query);
        Assert.False(request.Headers.ContainsKey("Authorization"));
    }
}
