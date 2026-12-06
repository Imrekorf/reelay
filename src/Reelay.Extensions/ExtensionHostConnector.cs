using Grpc.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Core.Entities;
using Reelay.Core.Services;
using Reelay.Extensions.Protocol;

namespace Reelay.Extensions;

/// <summary>
/// Keeps the extension host in step with the installed extensions and the registry in step with the host: every
/// <see cref="ExtensionsOptions.RefreshSeconds"/> (and after each install) it sends the installed versions when
/// the host has others loaded, then registers the host's providers. An extension's providers are only registered
/// under the keys its index declared, and may reach only its hosts; sideloaded providers only with
/// <see cref="ExtensionsOptions.AllowSideloading"/>. While the host is unreachable the last list stays (its
/// providers answer Unreachable) and the host is retried every few seconds.
/// </summary>
internal sealed class ExtensionHostConnector(
    Protocol.ExtensionHost.ExtensionHostClient host,
    ActiveCalls calls,
    IProviderRegistry registry,
    IProviderScorer scorer,
    InstalledExtensions installed,
    IOptionsMonitor<ExtensionsOptions> options,
    ILogger<ExtensionHostConnector> logger) : BackgroundService, IExtensionHostSync
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private string? _applied;
    private bool _unreachableLogged;

    public bool IsConfigured => true;

    public IReadOnlyList<ExtensionLoadState> Extensions { get; private set; } = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var reachable = await SyncAsync(stoppingToken).ConfigureAwait(false);
            var refresh = TimeSpan.FromSeconds(Math.Max(1, options.CurrentValue.RefreshSeconds));
            await Task.Delay(reachable ? refresh : RetryDelay, stoppingToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> SyncAsync(CancellationToken cancellationToken)
    {
        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var desired = await installed.LoadAsync(cancellationToken).ConfigureAwait(false);
            var loadable = desired.Where(d => d.Error is null).Select(d => ToRef(d.Installed)).ToList();
            var reply = await host.ListProvidersAsync(new ListProvidersRequest(), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!HasLoaded(reply, loadable))
                reply = await host.SetExtensionsAsync(new SetExtensionsRequest { Extensions = { loadable } }, cancellationToken: cancellationToken).ConfigureAwait(false);
            _unreachableLogged = false;
            Apply(reply, desired);
            return true;
        }
        catch (RpcException ex)
        {
            if (!_unreachableLogged)
                logger.LogWarning("Extension host at {Socket} is not reachable ({Status}); extension providers answer Unreachable until it is",
                    options.CurrentValue.HostSocket, ex.StatusCode);
            _unreachableLogged = true;
            return false;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private static ExtensionRef ToRef(InstalledExtension extension) =>
        new() { Id = extension.Id, Version = extension.Version, Assembly = extension.Assembly };

    private static bool HasLoaded(ListProvidersReply reply, IReadOnlyList<ExtensionRef> extensions) =>
        reply.Extensions.Count == extensions.Count
        && extensions.All(e => reply.Extensions.Any(s => s.Id == e.Id && s.Version == e.Version));

    private void Apply(ListProvidersReply reply, IReadOnlyList<DesiredExtension> desired)
    {
        var allowSideloading = options.CurrentValue.AllowSideloading;
        var state = $"{reply}|{allowSideloading}|{string.Join(';', desired.Select(d => $"{d.Installed.Id}:{string.Join(',', d.Installed.Hosts)}:{string.Join(',', d.Installed.ProviderKeys)}"))}";
        if (state == _applied)
            return;

        var byId = desired.ToDictionary(d => d.Installed.Id, d => d.Installed);
        var providers = reply.Providers.Select(p => ToProvider(p, byId, allowSideloading)).OfType<RemoteProvider>().ToList();
        registry.ReplaceExtensionProviders(providers);
        scorer.Invalidate();
        Extensions = desired.Select(d => d.Error is not null
            ? new ExtensionLoadState(d.Installed.Id, d.Installed.Version, d.Error)
            : new ExtensionLoadState(d.Installed.Id, d.Installed.Version, HostError(reply, d.Installed))).ToList();
        _applied = state;
        logger.LogInformation("Extension host serves {Count} providers: {Keys}", providers.Count, string.Join(", ", providers.Select(p => p.Descriptor.Key)));
    }

    private RemoteProvider? ToProvider(ProviderInfo info, IReadOnlyDictionary<string, InstalledExtension> installedById, bool allowSideloading)
    {
        if (string.IsNullOrEmpty(info.ExtensionId))
        {
            if (allowSideloading)
                return new RemoteProvider(info.ToDescriptor(), host, calls);
            logger.LogWarning("Sideloaded provider {Key} ignored; set Extensions:AllowSideloading to use it", info.Key);
            return null;
        }

        if (installedById.GetValueOrDefault(info.ExtensionId) is not { } extension
            || !extension.ProviderKeys.Contains(info.Key, StringComparer.OrdinalIgnoreCase))
        {
            logger.LogWarning("Provider {Key} of extension {Id} ignored: its index does not declare it", info.Key, info.ExtensionId);
            return null;
        }
        return new RemoteProvider(info.ToDescriptor(), host, calls, new HostAllowlist(extension.Hosts));
    }

    private static string? HostError(ListProvidersReply reply, InstalledExtension extension) =>
        reply.Extensions.FirstOrDefault(s => s.Id == extension.Id && s.Version == extension.Version) is { } status
            ? status.HasError ? status.Error : null
            : "not loaded by the extension host yet";
}
