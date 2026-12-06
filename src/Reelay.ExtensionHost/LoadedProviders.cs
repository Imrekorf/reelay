using Microsoft.Extensions.Options;
using Reelay.Providers.Abstractions;

namespace Reelay.ExtensionHost;

/// <summary>
/// Providers this host serves: those registered in DI plus the plugins, loaded once on first use.
/// Duplicate keys: the first one wins.
/// </summary>
public sealed class LoadedProviders
{
    private readonly Lazy<IReadOnlyDictionary<string, IMediaProvider>> _byKey;

    public LoadedProviders(IServiceProvider services, IOptions<ExtensionHostOptions> options, ILogger<LoadedProviders> logger)
    {
        _byKey = new Lazy<IReadOnlyDictionary<string, IMediaProvider>>(() =>
            Index(services.GetServices<IMediaProvider>().Concat(PluginLoader.Load(options.Value.PluginDirectory, services, logger)), logger));
    }

    public IEnumerable<IMediaProvider> All => _byKey.Value.Values;

    public IMediaProvider? Get(string key) => _byKey.Value.GetValueOrDefault(key);

    private static Dictionary<string, IMediaProvider> Index(IEnumerable<IMediaProvider> providers, ILogger logger)
    {
        var byKey = new Dictionary<string, IMediaProvider>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers)
        {
            var key = provider.Descriptor?.Key;
            if (string.IsNullOrWhiteSpace(key) || !byKey.TryAdd(key, provider))
                logger.LogWarning("Provider {Type} has no or a duplicate key ({Key}); ignored", provider.GetType().FullName, key);
        }
        logger.LogInformation("{Count} providers: {Keys}", byKey.Count, string.Join(", ", byKey.Keys));
        return byKey;
    }
}
