using Grpc.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Core.Services;
using Reelay.Extensions.Protocol;

namespace Reelay.Extensions;

/// <summary>
/// Keeps the registry's extension providers in step with the extension host: fetches the provider list every
/// <see cref="ExtensionsOptions.RefreshSeconds"/> and swaps it in when it changed. While the host is unreachable
/// the last list stays (its providers answer Unreachable) and the host is retried every few seconds.
/// </summary>
internal sealed class ExtensionHostConnector(
    Protocol.ExtensionHost.ExtensionHostClient host,
    ActiveCalls calls,
    IProviderRegistry registry,
    IProviderScorer scorer,
    IOptions<ExtensionsOptions> options,
    ILogger<ExtensionHostConnector> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private ListProvidersReply? _current;
    private bool _unreachableLogged;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var refresh = TimeSpan.FromSeconds(Math.Max(1, options.Value.RefreshSeconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            var reachable = await RefreshAsync(stoppingToken).ConfigureAwait(false);
            await Task.Delay(reachable ? refresh : RetryDelay, stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>Fetches the provider list and applies it when it changed; false when the host is unreachable.</summary>
    internal async Task<bool> RefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            var reply = await host.ListProvidersAsync(new ListProvidersRequest(), cancellationToken: cancellationToken).ConfigureAwait(false);
            _unreachableLogged = false;
            if (!reply.Equals(_current))
                Apply(reply);
            return true;
        }
        catch (RpcException ex)
        {
            if (!_unreachableLogged)
                logger.LogWarning("Extension host at {Socket} is not reachable ({Status}); extension providers answer Unreachable until it is",
                    options.Value.HostSocket, ex.StatusCode);
            _unreachableLogged = true;
            return false;
        }
    }

    private void Apply(ListProvidersReply reply)
    {
        registry.ReplaceExtensionProviders(reply.Providers.Select(p => new RemoteProvider(p.ToDescriptor(), host, calls)).ToList());
        scorer.Invalidate();
        _current = reply;
        logger.LogInformation("Extension host serves {Count} providers: {Keys}", reply.Providers.Count, string.Join(", ", reply.Providers.Select(p => p.Key)));
    }
}
