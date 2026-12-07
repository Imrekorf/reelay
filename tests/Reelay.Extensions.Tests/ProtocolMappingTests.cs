using Reelay.Extensions.Protocol;
using Reelay.Providers.Abstractions;

namespace Reelay.Extensions.Tests;

public sealed class ProtocolMappingTests
{
    [Fact]
    public void Unknown_stream_format_stays_invalid_for_the_sanitizer()
    {
        var reply = new ResolveReply { Outcome = Outcome.Success, Streams = { new StreamInfo { Url = "https://cdn.example/a.m3u8", Format = (Protocol.StreamFormat)99 } } };
        Assert.False(Enum.IsDefined(Assert.Single(reply.ToResult().Streams).Format));
    }

    [Fact]
    public void Success_with_only_unreadable_urls_is_an_error()
    {
        var reply = new ResolveReply { Outcome = Outcome.Success, Streams = { new StreamInfo { Url = "not a url" } } };
        Assert.Equal(ResolveOutcome.Error, reply.ToResult().Outcome);
    }

    [Fact]
    public void Unspecified_outcome_is_an_error() =>
        Assert.Equal(ResolveOutcome.Error, new ResolveReply().ToResult().Outcome);

    [Fact]
    public void Case_only_duplicate_headers_do_not_throw()
    {
        var info = new StreamInfo { Url = "https://cdn.example/a.m3u8", Format = Protocol.StreamFormat.Hls, Headers = { ["Referer"] = "a", ["referer"] = "b" } };
        var reply = new ResolveReply { Outcome = Outcome.Success, Streams = { info } };
        Assert.Single(Assert.Single(reply.ToResult().Streams).Headers);
    }

    [Theory]
    [InlineData("https://site.example/", "GE T")]
    [InlineData("https://site.example/", "")]
    [InlineData("/relative", "GET")]
    [InlineData("file:///data/reelay.db", "GET")]
    public void Unreadable_gateway_requests_map_to_null(string url, string method) =>
        Assert.Null(new GatewayRequest { Url = url, Method = method }.ToProviderRequest());

    [Fact]
    public void Http_request_round_trips()
    {
        var request = new ProviderHttpRequest
        {
            Url = new Uri("https://site.example/api?q=1"),
            Method = HttpMethod.Post,
            Referer = new Uri("https://site.example/"),
            Headers = new Dictionary<string, string> { ["X-A"] = "1" },
            Body = "{}",
            ContentType = "application/json",
            Destination = "document",
            ForceImpersonation = true,
            Timeout = TimeSpan.FromSeconds(3),
        };

        var back = request.ToGatewayRequest("id").ToProviderRequest()!;

        Assert.Equal(request with { Headers = null }, back with { Headers = null });
        Assert.Equal("1", back.Headers!["x-a"]);
    }
}
