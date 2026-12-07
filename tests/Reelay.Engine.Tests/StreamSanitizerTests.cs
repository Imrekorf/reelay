using Microsoft.Extensions.Logging.Abstractions;
using Reelay.Core.Engine.Selection;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Engine.Tests;

public sealed class StreamSanitizerTests
{
    private static Task<ResolveResult> Sanitize(params ResolvedStream[] streams) =>
        Sanitize(new FakeNetworkGuard("jellyfin.lan"), streams);

    private static Task<ResolveResult> Sanitize(IPublicNetworkGuard network, params ResolvedStream[] streams) =>
        new StreamSanitizer(network, NullLogger<StreamSanitizer>.Instance)
            .SanitizeAsync("test", new ResolveResult(ResolveOutcome.Success, streams), CancellationToken.None);

    private static ResolvedStream Stream(string url = "https://cdn.example/a.m3u8") => new() { Url = new Uri(url), Label = "a" };

    private static SubtitleTrack Subtitle(string url, string format = "vtt") => new("en", "English", new Uri(url), format);

    [Fact]
    public async Task Valid_stream_is_kept()
    {
        var stream = Stream() with { Headers = new Dictionary<string, string> { ["Referer"] = "https://site.example/" }, Impersonate = "chrome-131" };
        var result = await Sanitize(stream);
        Assert.Equal(ResolveOutcome.Success, result.Outcome);
        Assert.Equal(stream.Url, Assert.Single(result.Streams).Url);
    }

    [Theory]
    [InlineData("file:///data/reelay.db")]
    [InlineData("ftp://cdn.example/a.m3u8")]
    [InlineData("https://jellyfin.lan/a.m3u8")]
    public async Task Stream_with_unsafe_url_is_dropped(string url)
    {
        var result = await Sanitize(Stream(url), Stream());
        Assert.Equal(new Uri("https://cdn.example/a.m3u8"), Assert.Single(result.Streams).Url);
    }

    [Theory]
    [InlineData("X-Evil", "a\r\nX-Injected: 1")]
    [InlineData("Bad Name", "value")]
    [InlineData("Bad:Name", "value")]
    public async Task Stream_with_invalid_header_is_dropped(string name, string value)
    {
        var result = await Sanitize(Stream() with { Headers = new Dictionary<string, string> { [name] = value } });
        Assert.Equal(ResolveOutcome.Error, result.Outcome);
        Assert.StartsWith("all streams rejected", result.Detail);
    }

    [Theory]
    [InlineData("--exec=rm")]
    [InlineData("chrome rm")]
    public async Task Stream_with_invalid_impersonation_target_is_dropped(string target)
    {
        var result = await Sanitize(Stream() with { Impersonate = target });
        Assert.Equal(ResolveOutcome.Error, result.Outcome);
    }

    [Fact]
    public async Task Unknown_format_is_dropped()
    {
        var result = await Sanitize(Stream() with { Format = (StreamFormat)42 });
        Assert.Equal(ResolveOutcome.Error, result.Outcome);
    }

    [Fact]
    public async Task Invalid_subtitles_are_dropped_and_valid_ones_kept()
    {
        var stream = Stream() with
        {
            Subtitles =
            [
                Subtitle("https://subs.example/en.vtt"),
                Subtitle("https://jellyfin.lan/en.vtt"),
                Subtitle("file:///etc/passwd"),
                Subtitle("https://subs.example/x.vtt", format: "../vtt"),
            ],
        };
        var result = await Sanitize(stream);
        Assert.Equal(new Uri("https://subs.example/en.vtt"), Assert.Single(Assert.Single(result.Streams).Subtitles).Url);
    }

    [Fact]
    public async Task Text_is_stripped_of_control_characters_and_capped()
    {
        var result = await Sanitize(Stream() with { Label = "a\nb" + new string('x', 500), Height = -1 });
        var stream = Assert.Single(result.Streams);
        Assert.StartsWith("abx", stream.Label);
        Assert.Equal(StreamSanitizer.MaxTextLength, stream.Label!.Length);
        Assert.Null(stream.Height);
    }

    [Fact]
    public async Task Failures_and_empty_results_pass_through()
    {
        var sanitizer = new StreamSanitizer(new FakeNetworkGuard(), NullLogger<StreamSanitizer>.Instance);
        var failed = await sanitizer.SanitizeAsync("test", ResolveResult.Fail(ResolveOutcome.Blocked, "403"), CancellationToken.None);
        var empty = await sanitizer.SanitizeAsync("test", new ResolveResult(ResolveOutcome.Success, null!), CancellationToken.None);
        Assert.Equal(ResolveOutcome.Blocked, failed.Outcome);
        Assert.Equal(ResolveOutcome.Success, empty.Outcome);
        Assert.Empty(empty.Streams);
    }

    [Fact]
    public async Task Resolver_sanitizes_provider_answers()
    {
        var provider = new FakeProvider("p", (_, _, _) => Task.FromResult(ResolveResult.Found(Stream("https://jellyfin.lan/a.m3u8"))));
        await using var host = new TestHost([provider]);
        ((FakeNetworkGuard)host.Get<IPublicNetworkGuard>()).LocalHosts.Add("jellyfin.lan");
        var media = new MediaRef(MediaKind.Movie, 550, null, "Fight Club", 1999);

        var resolve = await host.Get<ProviderResolver>().ResolveAsync("p", media, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(ResolveOutcome.Error, resolve.Result.Outcome);
        Assert.Contains("local network", resolve.Result.Detail);
    }
}
