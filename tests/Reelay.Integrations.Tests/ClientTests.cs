using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Reelay.Core.Options;
using Reelay.Integrations.Arr;
using Reelay.Integrations.Bazarr;
using Reelay.Integrations.Jellyfin;
using Reelay.Integrations.Options;

namespace Reelay.Integrations.Tests;

public class BazarrClientTests
{
    private static BazarrClient Create(FakeHttp http) =>
        new(http, TestOptions.Of(new BazarrOptions { BaseUrl = "http://bazarr:6767/", ApiKey = "secret" }), NullLogger<BazarrClient>.Instance);

    [Fact]
    public async Task Episode_WithFileId_UsesTheSonarrWebhook()
    {
        var http = new FakeHttp((_, _) => FakeHttp.Json("\"Finished processing subtitles.\""));

        Assert.True(await Create(http).SearchEpisodeAsync(3, 77, 99, default));

        var call = Assert.Single(http.Requests);
        Assert.Equal("http://bazarr:6767/api/webhooks/sonarr", call.Url.AbsoluteUri);
        Assert.Equal("secret", call.Headers["X-API-KEY"]);
        var body = JsonNode.Parse(call.Body!)!;
        Assert.Equal("Download", (string?)body["eventType"]);
        Assert.Equal(77, (int?)body["episodes"]![0]!["id"]);
        Assert.Equal(99, (int?)body["episodeFiles"]![0]!["id"]);
    }

    [Fact]
    public async Task Movie_WithoutWebhook_FallsBackToSyncAndSearchMissing()
    {
        var http = new FakeHttp((r, _) => r.Method == HttpMethod.Patch ? new HttpResponseMessage(HttpStatusCode.NoContent) : null);

        Assert.True(await Create(http).SearchMovieAsync(7, 12, default));

        Assert.Equal(
            ["POST /api/webhooks/radarr", "PATCH /api/movies?radarrid=7&action=sync", "PATCH /api/movies?radarrid=7&action=search-missing"],
            http.Requests.Select(r => $"{r.Method} {r.Url.PathAndQuery}"));
    }

    [Fact]
    public async Task Failure_IsNotThrown()
    {
        var http = new FakeHttp((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        Assert.False(await Create(http).SearchMovieAsync(7, null, default));
    }

    [Fact]
    public async Task NotConfigured_DoesNothing()
    {
        var http = new FakeHttp((_, _) => throw new InvalidOperationException());
        var client = new BazarrClient(http, TestOptions.Of(new BazarrOptions()), NullLogger<BazarrClient>.Instance);
        Assert.False(await client.SearchMovieAsync(1, 1, default));
    }
}

public class JellyfinClientTests
{
    [Fact]
    public async Task Notify_PostsMappedPathsWithTokenHeaders()
    {
        var http = new FakeHttp((_, _) => new HttpResponseMessage(HttpStatusCode.NoContent));
        var client = new JellyfinClient(http,
            TestOptions.Of(new JellyfinOptions { BaseUrl = "http://jf:8096", ApiKey = "k", LibraryRootPath = "/media" }),
            TestOptions.Of(new LibraryOptions { RootPath = "/srv/library" }),
            NullLogger<JellyfinClient>.Instance);

        Assert.True(await client.NotifyChangedAsync(["/srv/library/movies/X (2020)/X (2020).mkv"], default));

        var call = Assert.Single(http.Requests);
        Assert.Equal("http://jf:8096/Library/Media/Updated", call.Url.AbsoluteUri);
        Assert.Equal("MediaBrowser Token=\"k\"", call.Headers["Authorization"]);
        Assert.Equal("k", call.Headers["X-Emby-Token"]);
        var update = JsonNode.Parse(call.Body!)!["updates"]![0]!;
        Assert.Equal("/media/movies/X (2020)/X (2020).mkv", (string?)update["path"]);
        Assert.Equal("Created", (string?)update["updateType"]);
    }

    [Fact]
    public async Task Notify_Refused_FallsBackToLibraryRefresh()
    {
        var http = new FakeHttp((r, _) => r.RequestUri!.AbsolutePath.EndsWith("/Library/Refresh")
            ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : new HttpResponseMessage(HttpStatusCode.BadRequest));
        var client = new JellyfinClient(http, TestOptions.Of(new JellyfinOptions { BaseUrl = "http://jf:8096", ApiKey = "k" }),
            TestOptions.Of(new LibraryOptions()), NullLogger<JellyfinClient>.Instance);

        Assert.True(await client.NotifyChangedAsync(["/m/x.mkv"], default));
        Assert.Equal(2, http.Requests.Count);
    }
}

public class ArrClientTests
{
    [Fact]
    public async Task ImportFolder_SendsScanCommandWithMoveMode()
    {
        var http = new FakeHttp((_, _) => FakeHttp.Json("""{"id":12,"status":"queued"}""", HttpStatusCode.Created));
        var radarr = new RadarrClient(http, TestOptions.Of(new RadarrOptions { BaseUrl = "http://radarr:7878", ApiKey = "rk" }));

        var command = await radarr.ImportFolderAsync("/data/.reelay-import/X", default);

        Assert.Equal((12, false), (command.Id, command.IsFinished));
        var call = Assert.Single(http.Requests);
        Assert.Equal("http://radarr:7878/api/v3/command", call.Url.AbsoluteUri);
        Assert.Equal("rk", call.Headers["X-Api-Key"]);
        var body = JsonNode.Parse(call.Body!)!;
        Assert.Equal(("DownloadedMoviesScan", "/data/.reelay-import/X", "Move"),
            ((string?)body["name"], (string?)body["path"], (string?)body["importMode"]));
    }

    [Fact]
    public async Task GetMovie_MapsFolderAndFile()
    {
        var http = new FakeHttp((_, _) => FakeHttp.Json(
            """[{"id":7,"tmdbId":603,"path":"/m/The Matrix (1999)","movieFile":{"id":40,"path":"/m/The Matrix (1999)/x.mkv"}}]"""));
        var radarr = new RadarrClient(http, TestOptions.Of(new RadarrOptions { BaseUrl = "http://radarr:7878", ApiKey = "rk" }));

        Assert.Equal(new ArrTitle(7, 603, "/m/The Matrix (1999)", "/m/The Matrix (1999)/x.mkv", 40), await radarr.GetMovieAsync(603, default));
    }

    [Fact]
    public async Task Sonarr_GetSeries_PrefersTvdbFilter()
    {
        var http = new FakeHttp((_, _) => FakeHttp.Json("""[{"id":3,"tvdbId":403245,"tmdbId":125988,"path":"/tv/Silo"}]"""));
        var sonarr = new SonarrClient(http, TestOptions.Of(new SonarrOptions { BaseUrl = "http://sonarr:8989", ApiKey = "sk" }));

        var series = await sonarr.GetSeriesAsync(125988, 403245, default);

        Assert.Equal(3, series!.Id);
        Assert.Equal("/api/v3/series?tvdbId=403245", Assert.Single(http.Requests).Url.PathAndQuery);
    }

    [Fact]
    public void NotConfigured_IsReportedNotThrown()
    {
        var radarr = new RadarrClient(new FakeHttp((_, _) => null), TestOptions.Of(new RadarrOptions { BaseUrl = "http://radarr:7878" }));
        Assert.False(radarr.IsConfigured);
    }
}
