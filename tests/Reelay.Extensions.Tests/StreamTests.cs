using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Reelay.Extensions.Streams;
using Reelay.Providers.Abstractions;

namespace Reelay.Extensions.Tests;

public class HlsPlaylistTests
{
    [Fact]
    public void Master_heights_and_renditions()
    {
        var playlist = HlsPlaylist.Parse(StreamFixture.Read("vixsrc-master.m3u8"), new Uri("https://vixsrc.to/playlist/170060?token=x"));

        Assert.True(playlist.IsMaster);
        Assert.Equal([480, 720], playlist.Variants.Select(v => v.Height));
        Assert.Equal(720, playlist.MaxHeight);
        Assert.Equal(2, playlist.Renditions.Count(r => r.Type == "AUDIO"));
        Assert.Equal(6, playlist.Renditions.Count(r => r.Type == "SUBTITLES"));
        Assert.Equal("eng", playlist.Renditions.Single(r => r.Type == "AUDIO" && r.IsDefault).Language);
    }

    [Fact]
    public void Relative_variant_urls_are_resolved()
    {
        const string text = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360,CODECS=\"avc1.64001f,mp4a.40.2\"\nlow/index.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1920x1080\n/abs/high.m3u8\n";
        var playlist = HlsPlaylist.Parse(text, new Uri("https://cdn.example/movie/master.m3u8"));

        Assert.Equal(new Uri("https://cdn.example/movie/low/index.m3u8"), playlist.Variants[0].Url);
        Assert.Equal(new Uri("https://cdn.example/abs/high.m3u8"), playlist.Variants[1].Url);
        Assert.Equal("avc1.64001f,mp4a.40.2", playlist.Variants[0].Codecs);
        Assert.Equal(1080, playlist.MaxHeight);
    }

    [Fact]
    public void Moviesapi_master_reaches_1080() =>
        Assert.Equal(1080, HlsPlaylist.Parse(StreamFixture.Read("moviesapi-master.m3u8"), new Uri("https://paretocdn.site/m.m3u8")).MaxHeight);

    [Fact]
    public void Media_playlist_is_valid_but_not_master()
    {
        var playlist = HlsPlaylist.Parse("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\nseg0.ts\n#EXT-X-ENDLIST\n", new Uri("https://cdn.example/x/720/index.m3u8"));
        Assert.True(playlist.IsValid);
        Assert.False(playlist.IsMaster);
        Assert.Null(playlist.MaxHeight);
    }

    [Fact]
    public void Media_playlist_lists_its_segments()
    {
        var playlist = HlsPlaylist.Parse("#EXTM3U\n#EXTINF:6,\nseg0.ts\n#EXTINF:6,\nhttps://other.example/seg1.png\n#EXT-X-ENDLIST\n", new Uri("https://cdn.example/x/index.m3u8"));
        Assert.Equal([new Uri("https://cdn.example/x/seg0.ts"), new Uri("https://other.example/seg1.png")], playlist.Segments);
        Assert.Empty(HlsPlaylist.Parse(StreamFixture.Read("vixsrc-master.m3u8"), new Uri("https://vixsrc.to/")).Segments);
    }

    [Theory]
    [InlineData("<html>Forbidden</html>")]
    [InlineData("")]
    public void Non_playlists_are_invalid(string text) => Assert.False(HlsPlaylist.Parse(text, new Uri("https://cdn.example/")).IsValid);
}

public class HlsProbeTests
{
    private const string Master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360\nlow.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1920x1080\nhigh.m3u8\n";
    private const string MediaPlaylist = "#EXTM3U\n#EXTINF:8,\nhttps://seg.example/s0\n#EXTINF:8,\nhttps://seg.example/s1\n";
    private static readonly string PngThenTs = "\uFFFDPNG\r\n\u001a\n\0\0\0\rIHDR" + new string('G', 8);

    private static AnswerHttp Cdn(ProviderHttpResponse segment) => new(req => req.Url.AbsolutePath switch
    {
        "/master.m3u8" => AnswerHttp.Ok(Master, req.Url),
        "/high.m3u8" => AnswerHttp.Ok(MediaPlaylist, req.Url),
        "/s0" => segment,
        _ => AnswerHttp.Status(HttpStatusCode.NotFound),
    });

    private static Task<HlsProbe.Result?> Probe(IProviderHttp http) =>
        HlsProbe.FetchAsync(AnswerHttp.Context(http), new ResolvedStream { Url = new Uri("https://cdn.example/master.m3u8") }, CancellationToken.None);

    [Fact]
    public async Task Checks_the_first_segment_of_the_best_variant()
    {
        var http = Cdn(AnswerHttp.Ok("G@\u0011"));
        var result = await Probe(http);

        Assert.NotNull(result);
        Assert.Equal(1080, result.Stream.Height);
        Assert.False(result.Stream.DisguisedSegments);
        Assert.Equal(["/master.m3u8", "/high.m3u8", "/s0"], http.Requests.Select(r => r.Url.AbsolutePath));
    }

    [Fact]
    public async Task Segments_behind_a_png_are_flagged() =>
        Assert.True((await Probe(Cdn(AnswerHttp.Ok(PngThenTs))))!.Stream.DisguisedSegments);

    [Fact]
    public async Task Dead_segments_drop_the_stream() =>
        Assert.Null(await Probe(Cdn(AnswerHttp.Status(HttpStatusCode.NotFound))));
}

public class HeightGuessTests
{
    [Theory]
    [InlineData("https://img1.hscow.com/hls/78164859/720/index_287.m3u8", 720)]
    [InlineData("https://cdn.example/movie_1080p.mp4", 1080)]
    [InlineData("https://img1.hscow.com/myhls/2026/4/Avatar/Hindi_480/index_266.m3u8", 480)]
    [InlineData("https://vercetti.org/movie/abc/bigtits.m3u8", null)]
    public void Height_is_guessed_from_url(string url, int? expected) => Assert.Equal(expected, HlsProbe.GuessHeight(new Uri(url)));
}

internal static class StreamFixture
{
    public static string Read(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
}

/// <summary>An <see cref="IProviderHttp"/> answering from a function; records requests.</summary>
internal sealed class AnswerHttp(Func<ProviderHttpRequest, ProviderHttpResponse> answer) : IProviderHttp
{
    public List<ProviderHttpRequest> Requests { get; } = [];
    public string UserAgent => "test-agent";
    public string? ImpersonationTarget => null;

    public Task<ProviderHttpResponse> SendAsync(ProviderHttpRequest request, CancellationToken cancellationToken)
    {
        lock (Requests)
            Requests.Add(request);
        return Task.FromResult(answer(request));
    }

    public static ProviderHttpResponse Ok(string body, Uri? url = null) => new() { StatusCode = HttpStatusCode.OK, Body = body, FinalUrl = url };
    public static ProviderHttpResponse Status(HttpStatusCode status) => new() { StatusCode = status };

    public static ProviderContext Context(IProviderHttp http) =>
        new() { Settings = new Dictionary<string, string?>(), Http = http, Logger = NullLogger.Instance };
}
