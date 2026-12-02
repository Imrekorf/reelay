using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Core.Data;
using Reelay.Core.Entities;
using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Providers;

/// <summary>
/// Built-in providers (DI <see cref="IEnumerable{IMediaProvider}"/>) plus plugins, loaded once on first use.
/// Duplicate keys: the first one wins (built-ins before plugins). Makes sure each provider has a
/// <see cref="ProviderState"/> row.
/// </summary>
public sealed class ProviderRegistry : IProviderRegistry
{
    private readonly IServiceProvider _services;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ProviderRegistry> _logger;
    private readonly Lazy<(IReadOnlyList<RegisteredProvider> List, Dictionary<string, RegisteredProvider> ByKey)> _providers;
    private readonly SemaphoreSlim _ensureLock = new(1, 1);
    private volatile bool _statesEnsured;

    public ProviderRegistry(
        IServiceProvider services,
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        IOptions<ProvidersOptions> options,
        ILoggerFactory loggerFactory)
    {
        _services = services;
        _scopeFactory = scopeFactory;
        _configuration = configuration;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<ProviderRegistry>();
        _providers = new Lazy<(IReadOnlyList<RegisteredProvider>, Dictionary<string, RegisteredProvider>)>(
            () => Build(options.Value.PluginDirectory), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public IReadOnlyList<RegisteredProvider> All => _providers.Value.List;

    public RegisteredProvider? Get(string key) =>
        key is not null && _providers.Value.ByKey.TryGetValue(key, out var p) ? p : null;

    public async Task<IReadOnlyList<string>> GetEnabledKeysAsync(MediaKind kind, CancellationToken cancellationToken)
    {
        await EnsureStatesAsync(cancellationToken).ConfigureAwait(false);
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReelayDbContext>();
        var states = await db.ProviderStates.AsNoTracking().ToDictionaryAsync(s => s.Key, cancellationToken).ConfigureAwait(false);
        return All
            .Where(p => p.Provider.Descriptor.Supports(kind))
            .Select(p => (p.Key, State: states.GetValueOrDefault(p.Key), p.Provider.Descriptor.EnabledByDefault))
            .Where(x => x.State?.IsEnabled ?? x.EnabledByDefault)
            .OrderBy(x => x.State?.Priority ?? 0)
            .ThenBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => x.Key)
            .ToList();
    }

    public ProviderContext CreateContext(string key)
    {
        var provider = Get(key) ?? throw new KeyNotFoundException($"Unknown provider '{key}'.");
        return new ProviderContext
        {
            Settings = GetEffectiveSettings(provider.Provider.Descriptor, _configuration),
            Http = _services.GetRequiredService<IProviderHttp>(),
            Logger = _loggerFactory.CreateLogger("Reelay.Providers." + key),
        };
    }

    /// <summary>Descriptor defaults overlaid with configuration section <c>Providers:{key}</c> (read live).</summary>
    public static IReadOnlyDictionary<string, string?> GetEffectiveSettings(ProviderDescriptor descriptor, IConfiguration configuration)
    {
        var settings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in descriptor.Settings)
            settings[definition.Name] = definition.DefaultValue;
        foreach (var child in configuration.GetSection($"{ProvidersOptions.Section}:{descriptor.Key}").GetChildren())
        {
            if (child.Value is not null)
                settings[child.Key] = child.Value;
        }
        return settings;
    }

    /// <summary>Creates missing <see cref="ProviderState"/> rows (once per process; cheap afterwards).</summary>
    public async Task EnsureStatesAsync(CancellationToken cancellationToken)
    {
        if (_statesEnsured)
            return;
        await _ensureLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_statesEnsured)
                return;
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReelayDbContext>();
            var existing = await db.ProviderStates.Select(s => s.Key).ToListAsync(cancellationToken).ConfigureAwait(false);
            var added = 0;
            foreach (var provider in All.Where(p => !existing.Contains(p.Key)))
            {
                db.ProviderStates.Add(new ProviderState { Key = provider.Key, IsEnabled = provider.Provider.Descriptor.EnabledByDefault });
                added++;
            }
            if (added > 0)
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            _statesEnsured = true;
        }
        catch (DbUpdateException ex)
        {
            _logger.LogDebug(ex, "Provider state rows were created concurrently");
        }
        finally
        {
            _ensureLock.Release();
        }
    }

    private (IReadOnlyList<RegisteredProvider>, Dictionary<string, RegisteredProvider>) Build(string? pluginDirectory)
    {
        var list = new List<RegisteredProvider>();
        var byKey = new Dictionary<string, RegisteredProvider>(StringComparer.OrdinalIgnoreCase);

        void Add(IMediaProvider provider, bool isPlugin)
        {
            var key = provider.Descriptor.Key;
            if (string.IsNullOrWhiteSpace(key))
            {
                _logger.LogWarning("Provider {Type} has no key; ignored", provider.GetType().FullName);
                return;
            }
            if (byKey.TryGetValue(key, out var existing))
            {
                _logger.LogWarning("Duplicate provider key {Key}: {Type} ignored, {Existing} is used",
                    key, provider.GetType().FullName, existing.Provider.GetType().FullName);
                return;
            }
            var registered = new RegisteredProvider(provider, isPlugin);
            list.Add(registered);
            byKey[key] = registered;
        }

        foreach (var provider in _services.GetServices<IMediaProvider>())
            Add(provider, false);
        foreach (var provider in PluginLoader.Load(pluginDirectory, _services, _logger))
            Add(provider, true);

        _logger.LogInformation("{Count} providers: {Keys}", list.Count, string.Join(", ", list.Select(p => p.Key)));
        return (list, byKey);
    }
}
