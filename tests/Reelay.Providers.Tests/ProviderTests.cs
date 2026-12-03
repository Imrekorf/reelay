using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reelay.Providers.Abstractions;
using Reelay.Providers.Providers;
using Reelay.Providers.Support;

namespace Reelay.Providers.Tests;

public class HlsPlaylistTests
{
    [Fact]
    public void Master_heights_and_renditions()
    {
        var playlist = HlsPlaylist.Parse(Fixture.Read("vixsrc-master.m3u8"), new Uri("https://vixsrc.to/playlist/170060?token=x"));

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
        Assert.Equal(1080, HlsPlaylist.Parse(Fixture.Read("moviesapi-master.m3u8"), new Uri("https://paretocdn.site/m.m3u8")).MaxHeight);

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
        Assert.Empty(HlsPlaylist.Parse(Fixture.Read("vixsrc-master.m3u8"), new Uri("https://vixsrc.to/")).Segments);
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

    private static FakeHttp Cdn(ProviderHttpResponse segment) => new(req => req.Url.AbsolutePath switch
    {
        "/master.m3u8" => FakeHttp.Ok(Master, req.Url),
        "/high.m3u8" => FakeHttp.Ok(MediaPlaylist, req.Url),
        "/s0" => segment,
        _ => FakeHttp.Status(HttpStatusCode.NotFound),
    });

    private static Task<HlsProbe.Result?> Probe(IProviderHttp http) =>
        HlsProbe.FetchAsync(Contexts.Create(http), new ResolvedStream { Url = new Uri("https://cdn.example/master.m3u8") }, CancellationToken.None);

    [Fact]
    public async Task Checks_the_first_segment_of_the_best_variant()
    {
        var http = Cdn(FakeHttp.Ok("G@\u0011"));
        var result = await Probe(http);

        Assert.NotNull(result);
        Assert.Equal(1080, result.Stream.Height);
        Assert.False(result.Stream.DisguisedSegments);
        Assert.Equal(["/master.m3u8", "/high.m3u8", "/s0"], http.Requests.Select(r => r.Url.AbsolutePath));
    }

    [Fact]
    public async Task Segments_behind_a_png_are_flagged() =>
        Assert.True((await Probe(Cdn(FakeHttp.Ok(PngThenTs))))!.Stream.DisguisedSegments);

    [Fact]
    public async Task Dead_segments_drop_the_stream() =>
        Assert.Null(await Probe(Cdn(FakeHttp.Status(HttpStatusCode.NotFound))));
}

public class UrlTests
{
    [Fact]
    public void Templates_fill_media_fields()
    {
        Assert.Equal("movie/550", MediaUrls.MediaPath(Media.FightClub, "movie/{tmdb}", "tv/{tmdb}/{season}/{episode}"));
        Assert.Equal("tv/1399/1/1", MediaUrls.MediaPath(Media.GameOfThronesS1E1, "movie/{tmdb}", "tv/{tmdb}/{season}/{episode}"));
        Assert.Equal("embed/tt0137523?title=Fight%20Club&y=1999", MediaUrls.FillTemplate("embed/{imdb}?title={title}&y={year}", Media.FightClub));
    }

    [Theory]
    [InlineData("https://site.example/", "/api/movie/1", "https://site.example/api/movie/1")]
    [InlineData("https://site.example", "api/movie/1", "https://site.example/api/movie/1")]
    [InlineData("https://site.example/sub/", "embed/1?x=1", "https://site.example/sub/embed/1?x=1")]
    [InlineData("https://site.example", "https://other.example/p", "https://other.example/p")]
    public void Combine_joins_base_and_path(string baseUrl, string path, string expected) =>
        Assert.Equal(new Uri(expected), MediaUrls.Combine(baseUrl, path));

    [Theory]
    [InlineData("https://img1.hscow.com/hls/78164859/720/index_287.m3u8", 720)]
    [InlineData("https://cdn.example/movie_1080p.mp4", 1080)]
    [InlineData("https://img1.hscow.com/myhls/2026/4/Avatar/Hindi_480/index_266.m3u8", 480)]
    [InlineData("https://vercetti.org/movie/abc/bigtits.m3u8", null)]
    public void Height_is_guessed_from_url(string url, int? expected) => Assert.Equal(expected, MediaUrls.GuessHeight(new Uri(url)));

    [Theory]
    [InlineData("English", "en")]
    [InlineData("eng", "en")]
    [InlineData("ger", "de")]
    [InlineData("gre", "el")]
    [InlineData("Español", "es")]
    [InlineData("اَلْعَرَبِيَّةُ", "ar")]
    [InlineData("বাংলা", "bn")]
    [InlineData("pt-BR", "pt")]
    [InlineData("English (SDH)", "en")]
    [InlineData("Filipino", "tl")]
    [InlineData("Und", "und")]
    [InlineData(null, "und")]
    public void Languages_normalise_to_iso_639_1(string? label, string expected) => Assert.Equal(expected, LanguageCodes.Normalize(label));

    [Theory]
    [InlineData("English", "en")]
    [InlineData("en-US", "en")]
    [InlineData("dut", "nl")]
    [InlineData("nld", "nl")]
    [InlineData("Original audio", null)]
    [InlineData("not a language at all", null)]
    [InlineData(null, null)]
    public void Audio_labels_map_to_iso_code_or_null(string? label, string? expected) => Assert.Equal(expected, LanguageCodes.ToIsoCode(label));

    [Fact]
    public void Language_lists_split_normalise_and_dedupe() =>
        Assert.Equal(["en", "de", "nl"], LanguageCodes.NormalizeList(["eng, de", "en", "dut"]));
}

public class VixSrcTests
{
    [Fact]
    public void Embed_page_yields_playlist_parameters()
    {
        var data = VixSrcProvider.ParseEmbed(Fixture.Read("vixsrc-embed.html"), new Uri("https://vixsrc.to/embed/170060"));

        Assert.NotNull(data);
        Assert.Equal(new Uri("https://vixsrc.to/playlist/170060"), data.PlaylistUrl);
        Assert.Equal("a80b4fa25c0f02c9b54afb24ca3250c3", data.Token);
        Assert.Equal("1801336495", data.Expires);
        Assert.False(data.CanPlayFhd);
    }

    [Fact]
    public void Playlist_url_only_asks_for_1080p_when_allowed()
    {
        var data = new VixSrcProvider.EmbedData(new Uri("https://vixsrc.to/playlist/1?b=1"), "tok", "123", CanPlayFhd: false);
        Assert.Equal("https://vixsrc.to/playlist/1?b=1&token=tok&expires=123&lang=en", VixSrcProvider.BuildPlaylistUrl(data, "en").AbsoluteUri);
        Assert.Contains("&h=1", VixSrcProvider.BuildPlaylistUrl(data with { CanPlayFhd = true }, null).Query);
    }

    [Fact]
    public async Task Resolves_api_embed_and_master()
    {
        var http = new FakeHttp(req => req.Url.AbsolutePath switch
        {
            "/api/tv/1399/1/1" => FakeHttp.Ok(Fixture.Read("vixsrc-api.json")),
            "/embed/629736" => FakeHttp.Ok(Fixture.Read("vixsrc-embed.html")),
            "/playlist/170060" when req.Url.Query.Contains("rendition=720p") => FakeHttp.Ok("#EXTM3U\n#EXTINF:4,\nseg0.ts\n", req.Url),
            "/playlist/170060" => FakeHttp.Ok(Fixture.Read("vixsrc-master.m3u8"), req.Url),
            "/playlist/seg0.ts" => FakeHttp.Ok("G@"),
            _ => FakeHttp.Status(HttpStatusCode.NotFound),
        });

        var result = await new VixSrcProvider().ResolveAsync(Media.GameOfThronesS1E1, Contexts.Create(http), CancellationToken.None);

        Assert.Equal(ResolveOutcome.Success, result.Outcome);
        var stream = Assert.Single(result.Streams);
        Assert.Equal(720, stream.Height);
        Assert.Contains("token=a80b4fa25c0f02c9b54afb24ca3250c3", stream.Url.Query);
        Assert.Equal("https://vixsrc.to/", stream.Headers["Referer"]);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1801336495), stream.ExpiresAt);
        Assert.Contains(stream.Subtitles, s => s.Language == "de" && s.Format == "m3u8");
        Assert.False(stream.DisguisedSegments);
        Assert.Equal(5, http.Requests.Count);
        Assert.Equal("bytes=0-1023", http.Requests[^1].Headers!["Range"]);
    }

    [Fact]
    public async Task Api_404_is_not_available()
    {
        var http = new FakeHttp(_ => FakeHttp.Status(HttpStatusCode.NotFound, "<html>404</html>"));
        var result = await new VixSrcProvider().ResolveAsync(Media.FightClub, Contexts.Create(http), CancellationToken.None);
        Assert.Equal(ResolveOutcome.NotAvailable, result.Outcome);
        Assert.Equal(new Uri("https://vixsrc.to/api/movie/550"), http.Requests[0].Url);
    }

    [Fact]
    public async Task Base_url_setting_moves_the_provider()
    {
        var http = new FakeHttp(_ => FakeHttp.Status(HttpStatusCode.NotFound));
        var settings = new Dictionary<string, string?> { ["BaseUrl"] = "https://vixsrc.example/" };
        await new VixSrcProvider().CheckAvailabilityAsync(Media.FightClub, Contexts.Create(http, settings), CancellationToken.None);
        Assert.Equal(new Uri("https://vixsrc.example/api/movie/550"), http.Requests[0].Url);
    }
}

public class VidrockTests
{
    private static readonly byte[] Key = Convert.FromHexString(VidrockProvider.DefaultKey);

    [Fact]
    public void Captured_server_urls_decrypt_with_the_player_key()
    {
        var servers = VidrockProvider.ReadServers(JsonNode.Parse(Fixture.Read("vidrock-movie.json")), new HashSet<string>());

        Assert.True(servers.Count >= 3);
        var urls = servers.Select(s => VidrockProvider.DecryptUrl(s.EncryptedUrl, Key)).ToList();
        Assert.All(urls, u => Assert.StartsWith("https://", u));
        Assert.StartsWith("https://vercetti.org/movie/", urls[0]);
    }

    [Fact]
    public void Decrypt_round_trips_base64url_nonce_cipher_tag()
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plain = Encoding.UTF8.GetBytes("https://cdn.example/master.m3u8");
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(Key, 16))
            aes.Encrypt(nonce, plain, cipher, tag);
        var token = Convert.ToBase64String([.. nonce, .. cipher, .. tag]).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        Assert.Equal("https://cdn.example/master.m3u8", VidrockProvider.DecryptUrl(token, Key));
        Assert.ThrowsAny<CryptographicException>(() => VidrockProvider.DecryptUrl(token, new byte[32]));
    }

    [Fact]
    public void Languages_filter_servers()
    {
        var json = JsonNode.Parse(Fixture.Read("vidrock-movie.json"));
        var english = VidrockProvider.ReadServers(json, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "english" });
        var all = VidrockProvider.ReadServers(json, new HashSet<string>());

        Assert.All(english, s => Assert.Equal("English", s.Language));
        Assert.True(all.Count > english.Count);
    }

    [Fact]
    public async Task Dead_mirrors_are_dropped()
    {
        var json = JsonNode.Parse(Fixture.Read("vidrock-movie.json"))!;
        var http = new FakeHttp(req =>
        {
            if (req.Url.Host == "vidrock.net")
                return FakeHttp.Ok(json.ToJsonString());
            return req.Url.Host == "vercetti.org"
                ? FakeHttp.Ok("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1920x1080\nhigh.m3u8\n", req.Url)
                : FakeHttp.Status(HttpStatusCode.BadGateway);
        });

        var result = await new VidrockProvider().ResolveAsync(Media.AvatarFireAndAsh, Contexts.Create(http), CancellationToken.None);

        var stream = Assert.Single(result.Streams);
        Assert.Equal(1080, stream.Height);
        Assert.Equal("https://vidrock.net/", stream.Headers["Referer"]);
        Assert.Equal(new Uri("https://vidrock.net/api/movie/83533"), http.Requests[0].Url);
    }
}

public class VidNestTests
{
    private const string Key = VidNestProvider.DefaultKey;

    // Shapes captured from the real servers (URLs shortened).
    private const string StreamsAnswer = """{"streams":[{"headers":{"Referer":"https://goodstream.cc/embed/x","Accept":"*/*"},"language":"English","quality":"720p","type":"hls","url":"https://goodstream.cc/pl/x/0-21"},{"language":"Original Audio","type":"mp4","url":"https://s2.example/movies/1999/fightclub.mkv"}]}""";
    private const string UrlAnswer = """{"quality":"auto","status":"success","type":"hls","url":"https://ss-cf.example/hls/abc","subtitles":[{"url":"https://subs.example/en.vtt","lang":"English"}]}""";
    private const string PlaylistAnswer = """{"data":{"stream":{"playlist":"https://cdn.example/master.m3u8"}},"headers":{"Referer":"https://vidlink.pro/","Connection":"keep-alive"}}""";

    private static string Envelope(string plaintext, string nonce = "n0nce")
    {
        var iv = RandomNumberGenerator.GetBytes(12);
        var plain = Encoding.UTF8.GetBytes(plaintext);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(SHA256.HashData(Encoding.UTF8.GetBytes($"{nonce}|{Key}")), 16))
            aes.Encrypt(iv, plain, cipher, tag);
        var d = Convert.ToBase64String([.. iv, .. cipher, .. tag]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $$"""{"v":2,"n":"{{nonce}}","d":"{{d}}"}""";
    }

    [Fact]
    public void Envelopes_decrypt_with_the_player_key()
    {
        Assert.Equal(StreamsAnswer, VidNestProvider.Unwrap(JsonNode.Parse(Envelope(StreamsAnswer)), Key)!.ToJsonString());
        Assert.ThrowsAny<CryptographicException>(() => VidNestProvider.Unwrap(JsonNode.Parse(Envelope(StreamsAnswer)), "wrong"));
        Assert.Equal(UrlAnswer, VidNestProvider.Unwrap(JsonNode.Parse(UrlAnswer), Key)!.ToJsonString());
    }

    [Fact]
    public void Stream_lists_keep_only_the_headers_the_cdn_needs()
    {
        var streams = VidNestProvider.ReadStreams(JsonNode.Parse(StreamsAnswer), "hollymoviehd");

        Assert.Equal(2, streams.Count);
        Assert.Equal(720, streams[0].Height);
        Assert.Equal("en", streams[0].AudioLanguage);
        Assert.Equal(["Referer"], streams[0].Headers.Keys);
        Assert.Equal("hollymoviehd (English)", streams[0].Label);
        Assert.Equal(StreamFormat.Mp4, streams[1].Format);
    }

    [Fact]
    public void Single_url_and_playlist_answers_are_read()
    {
        var single = Assert.Single(VidNestProvider.ReadStreams(JsonNode.Parse(UrlAnswer), "flixhq"));
        Assert.Equal(StreamFormat.Hls, single.Format);
        Assert.Equal("en", Assert.Single(single.Subtitles).Language);

        var playlist = Assert.Single(VidNestProvider.ReadStreams(JsonNode.Parse(PlaylistAnswer), "vidlink"));
        Assert.Equal(new Uri("https://cdn.example/master.m3u8"), playlist.Url);
        Assert.Equal(["Referer"], playlist.Headers.Keys);
    }

    [Fact]
    public async Task Asks_every_server_and_ignores_those_without_the_title()
    {
        var http = new FakeHttp(req => req.Url.AbsolutePath switch
        {
            "/flixhq/tv/4629/3/17" => FakeHttp.Ok(Envelope(UrlAnswer)),
            "/hls/abc" => FakeHttp.Ok("#EXTM3U\n#EXTINF:4,\nseg0.ts\n", req.Url),
            "/hls/seg0.ts" => FakeHttp.Ok("G@"),
            _ => FakeHttp.Status(HttpStatusCode.BadGateway, "<html>502</html>"),
        });
        var media = new MediaRef(MediaKind.Tv, 4629, null, "Stargate SG-1", 1997, 3, 17);

        var result = await new VidNestProvider().ResolveAsync(media, Contexts.Create(http), CancellationToken.None);

        Assert.Equal(new Uri("https://ss-cf.example/hls/abc"), Assert.Single(result.Streams).Url);
        Assert.Equal(5, http.Requests.Count(r => r.Url.Host == "promox.vidnest.fun"));
        Assert.All(http.Requests.Where(r => r.Url.Host == "promox.vidnest.fun"), r => Assert.Contains("_n=", r.Url.Query));
    }

    [Fact]
    public async Task Servers_without_the_title_mean_not_available_but_network_failures_do_not()
    {
        var missing = await new VidNestProvider().ResolveAsync(Media.FightClub,
            Contexts.Create(new FakeHttp(_ => FakeHttp.Status(HttpStatusCode.BadGateway))), CancellationToken.None);
        Assert.Equal(ResolveOutcome.NotAvailable, missing.Outcome);

        var down = await new VidNestProvider().ResolveAsync(Media.FightClub,
            Contexts.Create(new FakeHttp(_ => new ProviderHttpResponse { Error = "DNS: no such host" })), CancellationToken.None);
        Assert.Equal(ResolveOutcome.Unreachable, down.Outcome);
    }

    [Fact]
    public async Task Servers_setting_picks_the_proxy_paths()
    {
        var http = new FakeHttp(_ => FakeHttp.Status(HttpStatusCode.BadGateway));
        var settings = new Dictionary<string, string?> { ["Servers"] = "ophim, vidzee" };
        await new VidNestProvider().ResolveAsync(Media.FightClub, Contexts.Create(http, settings), CancellationToken.None);
        Assert.Equal(["/ophim/movie/550", "/vidzee/movie/550"], http.Requests.Select(r => r.Url.AbsolutePath).Order());
    }
}

public class MoviesApiTests
{
    [Fact]
    public void Sources_and_tracks_are_read()
    {
        var source = Assert.Single(MoviesApiProvider.ReadSources(JsonNode.Parse(Fixture.Read("moviesapi-movie.json"))));
        Assert.Equal("paretocdn.site", source.Url.Host);
        var track = Assert.Single(source.Subtitles);
        Assert.Equal("und", track.Language);
        Assert.Equal("vtt", track.Format);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796152916 + 43200), MoviesApiProvider.Expiry(source.Url));
    }

    [Fact]
    public void Result_false_means_no_sources() =>
        Assert.Empty(MoviesApiProvider.ReadSources(JsonNode.Parse("{\"result\":false,\"sources\":[]}")));

    [Fact]
    public async Task Sends_player_key_and_probes_master()
    {
        var http = new FakeHttp(req => req.Url.Host == "moviesapi.to"
            ? FakeHttp.Ok(Fixture.Read("moviesapi-movie.json"))
            : FakeHttp.Ok(Fixture.Read("moviesapi-master.m3u8"), req.Url));

        var result = await new MoviesApiProvider().ResolveAsync(Media.AvatarFireAndAsh, Contexts.Create(http), CancellationToken.None);

        Assert.Equal(1080, Assert.Single(result.Streams).Height);
        Assert.Equal(new Uri("https://moviesapi.to/api/vidora/v1/movie/83533"), http.Requests[0].Url);
        Assert.Equal(MoviesApiProvider.DefaultPlayerKey, http.Requests[0].Headers!["x-player-key"]);
    }
}

public class VidLinkTests
{
    [Fact]
    public void Mp4_qualities_become_streams_best_first_with_cdn_user_agent()
    {
        var streams = VidLinkProvider.ReadStreams(JsonNode.Parse(Fixture.Read("vidlink-movie.json"))!, "okhttp/4.12.0", "https://vidlink.pro");

        Assert.Equal([2160, 1080, 480, 360], streams.Select(s => s.Height));
        Assert.All(streams, s => Assert.Equal(StreamFormat.Mp4, s.Format));
        Assert.All(streams, s => Assert.Equal("okhttp/4.12.0", s.Headers["User-Agent"]));
        Assert.All(streams, s => Assert.False(s.Headers.ContainsKey("Referer")));
        var languages = streams[0].Subtitles.Select(s => s.Language).ToList();
        Assert.Contains("en", languages);
        Assert.Contains("ar", languages);
        Assert.Contains("hi", languages);
    }

    [Fact]
    public void Hls_answer_uses_playlist_and_its_headers()
    {
        var json = JsonNode.Parse("""{"stream":{"type":"hls","playlist":"https://cdn.example/m.m3u8","headers":{"referer":"https://x.example/"},"captions":[]}}""")!;
        var stream = Assert.Single(VidLinkProvider.ReadStreams(json, "ua", "https://vidlink.pro"));
        Assert.Equal(StreamFormat.Hls, stream.Format);
        Assert.Equal("https://x.example/", stream.Headers["Referer"]);
    }

    [Fact]
    public async Task Token_service_then_api()
    {
        var http = new FakeHttp(req => req.Url.Host switch
        {
            "enc-dec.app" => FakeHttp.Ok("{\"status\":200,\"result\":\"TOKEN_1\"}"),
            "vidlink.pro" => FakeHttp.Ok(Fixture.Read("vidlink-movie.json")),
            _ => FakeHttp.Status(HttpStatusCode.NotFound),
        });

        var result = await new VidLinkProvider().ResolveAsync(Media.GameOfThronesS1E1, Contexts.Create(http), CancellationToken.None);

        Assert.Equal(ResolveOutcome.Success, result.Outcome);
        Assert.Equal(new Uri("https://enc-dec.app/api/enc-vidlink?text=1399"), http.Requests[0].Url);
        Assert.Equal("/api/b/tv/TOKEN_1/1/1", http.Requests[1].Url.AbsolutePath);
        Assert.Equal(2, http.Requests.Count);
    }
}

public class RegistrationTests
{
    [Fact]
    public void All_built_in_providers_are_registered_with_valid_descriptors()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddReelayProviders(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Http:TimeoutSeconds"] = "7" }).Build());
        using var provider = services.BuildServiceProvider();

        var providers = provider.GetServices<IMediaProvider>().ToList();
        var keys = providers.Select(p => p.Descriptor.Key).ToList();

        Assert.Equal(["moviesapi", "vidlink", "vidnest", "vidrock", "vixsrc"], keys.Order());
        Assert.All(keys, k => Assert.Equal(k.ToLowerInvariant(), k));
        Assert.All(providers, p => Assert.False(string.IsNullOrEmpty(p.Descriptor.Settings.Single(s => s.Name == "BaseUrl").DefaultValue)));
        Assert.IsType<Http.ProviderHttp>(provider.GetRequiredService<IProviderHttp>());
        Assert.Equal(7, provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Http.ProviderHttpOptions>>().Value.TimeoutSeconds);
    }
}
