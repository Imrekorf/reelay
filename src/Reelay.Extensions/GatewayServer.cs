using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Extensions.Protocol;
using Reelay.Providers.Abstractions;

namespace Reelay.Extensions;

/// <summary>Serves <see cref="GatewayService"/> on its own Kestrel, bound only to the gateway socket (never the API port).</summary>
internal sealed class GatewayServer(IProviderHttp http, ActiveCalls calls, ILoggerFactory loggerFactory, IOptions<ExtensionsOptions> options)
    : IHostedService, IAsyncDisposable
{
    private WebApplication? _app;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var socket = options.Value.GatewaySocket;
        var builder = WebApplication.CreateSlimBuilder().ListenOnUnixSocket(socket);
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(loggerFactory);
        builder.Services.AddSingleton(http);
        builder.Services.AddSingleton(calls);

        _app = builder.Build();
        _app.MapGrpcService<GatewayService>();
        _app.OpenSocketToAllUsers(socket);
        await _app.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken) => _app?.StopAsync(cancellationToken) ?? Task.CompletedTask;

    public ValueTask DisposeAsync() => _app?.DisposeAsync() ?? ValueTask.CompletedTask;
}
