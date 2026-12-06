using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reelay.ExtensionHost;
using Reelay.Extensions.Protocol;
using Reelay.Providers.Abstractions;

namespace Reelay.Extensions.Tests;

/// <summary>A real extension host and gateway on Unix sockets in a temp folder.</summary>
internal sealed class Sandbox : IAsyncDisposable
{
    private readonly DirectoryInfo _directory;
    private readonly GatewayServer _gateway;
    private readonly WebApplication _host;

    private Sandbox(DirectoryInfo directory, GatewayServer gateway, WebApplication host, FakeHttp http, ActiveCalls calls)
    {
        _directory = directory;
        _gateway = gateway;
        _host = host;
        Http = http;
        Calls = calls;
        Client = new Protocol.ExtensionHost.ExtensionHostClient(UnixSocketGrpc.CreateChannel(SocketPath(directory, "host")));
        Gateway = new Gateway.GatewayClient(UnixSocketGrpc.CreateChannel(SocketPath(directory, "gateway")));
    }

    public FakeHttp Http { get; }
    public ActiveCalls Calls { get; }
    public Protocol.ExtensionHost.ExtensionHostClient Client { get; }
    public Gateway.GatewayClient Gateway { get; }

    public static Task<Sandbox> StartAsync(params IMediaProvider[] providers) => StartAsync(null, providers);

    /// <param name="extensionsDirectory">The host's ExtensionHost:ExtensionsDirectory (installed extensions).</param>
    public static async Task<Sandbox> StartAsync(string? extensionsDirectory, params IMediaProvider[] providers)
    {
        var directory = Directory.CreateTempSubdirectory("rx-");
        var (hostSocket, gatewaySocket) = (SocketPath(directory, "host"), SocketPath(directory, "gateway"));
        var http = new FakeHttp();
        var calls = new ActiveCalls();
        var gateway = new GatewayServer(http, calls, NullLoggerFactory.Instance,
            Options.Create(new ExtensionsOptions { HostSocket = hostSocket, GatewaySocket = gatewaySocket }));
        await gateway.StartAsync(CancellationToken.None);

        var host = ExtensionHostApp.Build(
            [$"--ExtensionHost:Socket={hostSocket}", $"--ExtensionHost:GatewaySocket={gatewaySocket}", "--Logging:LogLevel:Default=Warning",
                $"--ExtensionHost:ExtensionsDirectory={extensionsDirectory}"],
            services =>
            {
                foreach (var provider in providers)
                    services.AddSingleton(provider);
            });
        await host.StartAsync();
        return new Sandbox(directory, gateway, host, http, calls);
    }

    public async Task<RemoteProvider> RemoteAsync(string key)
    {
        var info = (await Client.ListProvidersAsync(new ListProvidersRequest())).Providers.Single(p => p.Key == key);
        return new RemoteProvider(info.ToDescriptor(), Client, Calls);
    }

    public ProviderContext Context(params (string Name, string? Value)[] settings) => new()
    {
        Settings = settings.ToDictionary(s => s.Name, s => s.Value, StringComparer.OrdinalIgnoreCase),
        Http = Http,
        Logger = NullLogger.Instance,
    };

    private static string SocketPath(DirectoryInfo directory, string name) => Path.Combine(directory.FullName, name + ".sock");

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        await _host.DisposeAsync();
        await _gateway.StopAsync(CancellationToken.None);
        await _gateway.DisposeAsync();
        _directory.Delete(recursive: true);
    }
}

internal sealed class FakeHttp : IProviderHttp
{
    public List<ProviderHttpRequest> Requests { get; } = [];
    public string UserAgent => "test-agent";
    public string? ImpersonationTarget => "chrome";
    public string Answer { get; set; } = "https://cdn.example/echo/index.m3u8";

    public Task<ProviderHttpResponse> SendAsync(ProviderHttpRequest request, CancellationToken cancellationToken)
    {
        lock (Requests)
            Requests.Add(request);
        return Task.FromResult(new ProviderHttpResponse { StatusCode = HttpStatusCode.OK, Body = Answer, FinalUrl = request.Url });
    }
}

internal static class TestMedia
{
    public static readonly MediaRef FightClub = new(Providers.Abstractions.MediaKind.Movie, 550, "tt0137523", "Fight Club", 1999);
}
