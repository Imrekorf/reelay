using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reelay.Core.Data;
using Reelay.Core.Entities;
using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Providers;

/// <summary>
/// The extension host's providers, plus any registered in DI (<see cref="IEnumerable{IMediaProvider}"/>: none in
/// Reelay itself, which ships no providers; tests use it), as an immutable snapshot that
/// <see cref="ReplaceExtensionProviders"/> swaps; calls in progress keep their instance. Duplicate keys: the first
/// one wins (DI before extensions). Makes sure each provider has a <see cref="ProviderState"/> row.
/// </summary>
public sealed class ProviderRegistry : IProviderRegistry
{
    private readonly IServiceProvider _services;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ProviderRegistry> _logger;
    private readonly Lazy<IReadOnlyList<IMediaProvider>> _registered;
    private readonly Lock _swapLock = new();
    private readonly SemaphoreSlim _ensureLock = new(1, 1);
    private IReadOnlyList<IMediaProvider> _extensions = [];
    private volatile Snapshot? _snapshot;
    private int _ensuredVersion = -1;

    public ProviderRegistry(
        IServiceProvider services,
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILoggerFactory loggerFactory)
    {
        _services = services;
        _scopeFactory = scopeFactory;
        _configuration = configuration;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<ProviderRegistry>();
        _registered = new Lazy<IReadOnlyList<IMediaProvider>>(() => _services.GetServices<IMediaProvider>().ToList());
    }

    public IReadOnlyList<RegisteredProvider> All => Current.List;

    public RegisteredProvider? Get(string key) =>
        key is not null && Current.ByKey.TryGetValue(key, out var p) ? p : null;

    public void ReplaceExtensionProviders(IReadOnlyList<IMediaProvider> providers)
    {
        lock (_swapLock)
        {
            _extensions = providers;
            _snapshot = Build((_snapshot?.Version ?? 0) + 1);
        }
    }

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
    /// <remarks>Again after every <see cref="ReplaceExtensionProviders"/>.</remarks>
    public async Task EnsureStatesAsync(CancellationToken cancellationToken)
    {
        var snapshot = Current;
        if (Volatile.Read(ref _ensuredVersion) == snapshot.Version)
            return;
        await _ensureLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_ensuredVersion == snapshot.Version)
                return;
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReelayDbContext>();
            var existing = await db.ProviderStates.Select(s => s.Key).ToListAsync(cancellationToken).ConfigureAwait(false);
            var added = 0;
            foreach (var provider in snapshot.List.Where(p => !existing.Contains(p.Key)))
            {
                db.ProviderStates.Add(new ProviderState { Key = provider.Key, IsEnabled = provider.Provider.Descriptor.EnabledByDefault });
                added++;
            }
            if (added > 0)
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _ensuredVersion, snapshot.Version);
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

    private Snapshot Current => _snapshot ?? BuildFirst();

    private Snapshot BuildFirst()
    {
        lock (_swapLock)
            return _snapshot ??= Build(0);
    }

    private Snapshot Build(int version)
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

        foreach (var provider in _registered.Value)
            Add(provider, false);
        foreach (var provider in _extensions)
            Add(provider, true);

        _logger.LogInformation("{Count} providers: {Keys}", list.Count, string.Join(", ", list.Select(p => p.Key)));
        return new Snapshot(version, list, byKey);
    }

    private sealed record Snapshot(int Version, IReadOnlyList<RegisteredProvider> List, IReadOnlyDictionary<string, RegisteredProvider> ByKey);
}
