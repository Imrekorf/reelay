using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reelay.Core.Services;
using Reelay.Extensions.Protocol;
using Reelay.Providers.Abstractions;

namespace Reelay.Extensions.Tests;

public sealed class SandboxTests
{
    [Fact]
    public async Task Lists_providers_with_their_settings()
    {
        await using var sandbox = await Sandbox.StartAsync(new EchoProvider());

        var descriptor = (await sandbox.RemoteAsync("echo")).Descriptor;

        Assert.Equal(("echo", "ECHO", true, false), (descriptor.Key, descriptor.DisplayName, descriptor.SupportsMovies, descriptor.SupportsTv));
        Assert.Equal(new ProviderSettingDefinition("BaseUrl", "Base URL", "https://echo.example"), descriptor.Settings[0]);
        Assert.Equal(new ProviderSettingDefinition("Token", "Token", null, IsSecret: true), descriptor.Settings[1]);
    }

    [Fact]
    public async Task Resolve_round_trips_with_http_through_the_gateway()
    {
        await using var sandbox = await Sandbox.StartAsync(new EchoProvider());
        var provider = await sandbox.RemoteAsync("echo");

        var result = await provider.ResolveAsync(TestMedia.FightClub, sandbox.Context(("BaseUrl", "https://mirror.example"), ("Token", "secret")), CancellationToken.None);

        Assert.Equal(ResolveOutcome.Success, result.Outcome);
        var stream = Assert.Single(result.Streams);
        Assert.Equal(new Uri("https://cdn.example/echo/index.m3u8"), stream.Url);
        Assert.Equal("test-agent", stream.Headers["user-agent"]);
        Assert.Equal(("chrome", 1080, "Fight Club"), (stream.Impersonate, stream.Height, stream.Label));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(2_000_000_000), stream.ExpiresAt);
        Assert.Equal(new Uri("https://subs.example/en.vtt"), Assert.Single(stream.Subtitles).Url);

        var request = Assert.Single(sandbox.Http.Requests);
        Assert.Equal(new Uri("https://mirror.example/api/550"), request.Url);
        Assert.Equal("secret", request.Headers!["X-Token"]);
    }

    [Fact]
    public async Task Gateway_serves_only_running_calls()
    {
        await using var sandbox = await Sandbox.StartAsync();
        static GatewayRequest Request(string callId) => new() { CallId = callId, Url = "https://site.example/", Method = "GET", Destination = "empty" };

        var outside = await sandbox.Gateway.SendAsync(Request("guessed"));
        string callId;
        using (var call = sandbox.Calls.Begin("echo"))
        {
            callId = call.Id;
            Assert.False((await sandbox.Gateway.SendAsync(Request(callId))).HasError);
        }
        var finished = await sandbox.Gateway.SendAsync(Request(callId));

        Assert.Contains("no provider call", outside.Error);
        Assert.Contains("no provider call", finished.Error);
        Assert.Single(sandbox.Http.Requests);
    }

    [Theory]
    [InlineData("X-Evil", "a\r\nX-Injected: 1", "empty")]
    [InlineData("Bad Name", "value", "empty")]
    [InlineData("Referer", "https://site.example/", "doc\r\nument")]
    public async Task Gateway_refuses_header_injection(string header, string value, string destination)
    {
        await using var sandbox = await Sandbox.StartAsync();
        using var call = sandbox.Calls.Begin("echo");
        var request = new GatewayRequest { CallId = call.Id, Url = "https://site.example/", Method = "GET", Destination = destination };
        request.Headers[header] = value;

        var reply = await sandbox.Gateway.SendAsync(request);

        Assert.Contains("gateway refused", reply.Error);
        Assert.Empty(sandbox.Http.Requests);
    }

    [Fact]
    public async Task Provider_exception_becomes_an_error_result()
    {
        await using var sandbox = await Sandbox.StartAsync(new ThrowingProvider());
        var result = await (await sandbox.RemoteAsync("throws")).ResolveAsync(TestMedia.FightClub, sandbox.Context(), CancellationToken.None);
        Assert.Equal((ResolveOutcome.Error, "InvalidOperationException: boom"), (result.Outcome, result.Detail));
    }

    [Fact]
    public async Task Cancellation_reaches_the_provider()
    {
        var slow = new SlowProvider();
        await using var sandbox = await Sandbox.StartAsync(slow);
        var provider = await sandbox.RemoteAsync("slow");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.ResolveAsync(TestMedia.FightClub, sandbox.Context(), cts.Token));

        await slow.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Unreachable_host_answers_unreachable()
    {
        var client = new Protocol.ExtensionHost.ExtensionHostClient(UnixSocketGrpc.CreateChannel(Path.Combine(Path.GetTempPath(), $"rx-missing-{Guid.NewGuid():N}.sock")));
        var provider = new RemoteProvider(new ProviderDescriptor { Key = "gone", DisplayName = "Gone" }, client, new ActiveCalls());
        var context = new ProviderContext { Settings = new Dictionary<string, string?>(), Http = new FakeHttp(), Logger = NullLogger.Instance };

        var resolve = await provider.ResolveAsync(TestMedia.FightClub, context, CancellationToken.None);
        var availability = await provider.CheckAvailabilityAsync(TestMedia.FightClub, context, CancellationToken.None);

        Assert.Equal(ResolveOutcome.Unreachable, resolve.Outcome);
        Assert.Equal(Providers.Abstractions.Availability.Unknown, availability.Availability);
    }

    [Fact]
    public async Task Connector_registers_the_host_providers_when_they_change()
    {
        await using var sandbox = await Sandbox.StartAsync(new EchoProvider(), new ThrowingProvider());
        var registry = Substitute.For<IProviderRegistry>();
        var connector = new ExtensionHostConnector(sandbox.Client, sandbox.Calls, registry, Substitute.For<IProviderScorer>(),
            Options.Create(new ExtensionsOptions()), NullLogger<ExtensionHostConnector>.Instance);

        Assert.True(await connector.RefreshAsync(CancellationToken.None));
        Assert.True(await connector.RefreshAsync(CancellationToken.None));

        registry.Received(1).ReplaceExtensionProviders(Arg.Is<IReadOnlyList<IMediaProvider>>(
            list => list.Select(p => p.Descriptor.Key).Order().SequenceEqual(new[] { "echo", "throws" })));
    }
}
