using Microsoft.Extensions.Options;
using Reelay.Extensions.Protocol;
using Reelay.Providers.Abstractions;

namespace Reelay.ExtensionHost;

/// <summary>
/// Providers this host serves: those registered in DI and the sideloaded plugins (loaded once on first use), then
/// the installed extensions set by the API (<see cref="SetExtensions"/>), as a snapshot that is swapped; calls
/// in progress keep their instance. Duplicate keys: the first one wins.
/// </summary>
public sealed class LoadedProviders
{
    private readonly IServiceProvider _services;
    private readonly IOptions<ExtensionHostOptions> _options;
    private readonly ILogger<LoadedProviders> _logger;
    private readonly Lazy<IReadOnlyList<IMediaProvider>> _sideloaded;
    private readonly Lock _swapLock = new();
    private IReadOnlyList<Installed> _installed = [];
    private volatile Snapshot? _snapshot;

    public LoadedProviders(IServiceProvider services, IOptions<ExtensionHostOptions> options, ILogger<LoadedProviders> logger)
    {
        _services = services;
        _options = options;
        _logger = logger;
        _sideloaded = new Lazy<IReadOnlyList<IMediaProvider>>(() =>
            services.GetServices<IMediaProvider>().Concat(PluginLoader.Load(options.Value.PluginDirectory, services, logger)).ToList());
    }

    public IEnumerable<ProviderInfo> All => Current.Infos;

    public IReadOnlyList<ExtensionStatus> Extensions => Current.Statuses;

    public IMediaProvider? Get(string key) => Current.ByKey.GetValueOrDefault(key);

    /// <summary>Keeps the versions already loaded, loads the new ones and unloads the rest.</summary>
    public void SetExtensions(IReadOnlyList<ExtensionRef> extensions)
    {
        lock (_swapLock)
        {
            var previous = _installed;
            var next = extensions.DistinctBy(e => e.Id).Select(e => previous.FirstOrDefault(p => p.Ref.Equals(e)) ?? Load(e)).ToList();
            _installed = next;
            _snapshot = Build();
            foreach (var replaced in previous.Except(next))
                replaced.Loaded?.Unload();
        }
    }

    private Snapshot Current
    {
        get
        {
            if (_snapshot is { } snapshot)
                return snapshot;
            lock (_swapLock)
                return _snapshot ??= Build();
        }
    }

    private Installed Load(ExtensionRef extension)
    {
        if (!extension.IsValid())
            return Failed(extension, "invalid id, version or assembly name");
        if (string.IsNullOrWhiteSpace(_options.Value.ExtensionsDirectory))
            return Failed(extension, "this extension host has no extensions directory (ExtensionHost:ExtensionsDirectory)");

        var path = Path.Combine(ExtensionNames.Folder(Path.GetFullPath(_options.Value.ExtensionsDirectory), extension.Id, extension.Version), extension.Assembly);
        if (!File.Exists(path))
            return Failed(extension, $"{extension.Assembly} not found in {extension.Id}/{extension.Version}");
        try
        {
            var loaded = PluginLoader.LoadExtension($"{extension.Id}-{extension.Version}", path, _services, _logger);
            _logger.LogInformation("Loaded extension {Id} {Version}", extension.Id, extension.Version);
            return new Installed(extension, loaded, null);
        }
        catch (Exception ex)
        {
            return Failed(extension, ex is InvalidDataException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private Installed Failed(ExtensionRef extension, string error)
    {
        _logger.LogError("Extension {Id} {Version} not loaded: {Error}", extension.Id, extension.Version, error);
        return new Installed(extension, null, error);
    }

    private Snapshot Build()
    {
        var byKey = new Dictionary<string, IMediaProvider>(StringComparer.OrdinalIgnoreCase);
        var infos = new List<ProviderInfo>();
        void Add(IMediaProvider provider, string extensionId)
        {
            var key = provider.Descriptor?.Key;
            if (string.IsNullOrWhiteSpace(key) || !byKey.TryAdd(key, provider))
            {
                _logger.LogWarning("Provider {Type} has no or a duplicate key ({Key}); ignored", provider.GetType().FullName, key);
                return;
            }
            var info = provider.Descriptor!.ToInfo();
            info.ExtensionId = extensionId;
            infos.Add(info);
        }

        foreach (var provider in _sideloaded.Value)
            Add(provider, string.Empty);
        foreach (var installed in _installed.Where(i => i.Loaded is not null))
        foreach (var provider in installed.Loaded!.Providers)
            Add(provider, installed.Ref.Id);

        var statuses = _installed.Select(i => i.Status).ToList();
        _logger.LogInformation("{Count} providers: {Keys}", byKey.Count, string.Join(", ", byKey.Keys));
        return new Snapshot(byKey, infos, statuses);
    }

    private sealed record Installed(ExtensionRef Ref, LoadedExtension? Loaded, string? Error)
    {
        public ExtensionStatus Status
        {
            get
            {
                var status = new ExtensionStatus { Id = Ref.Id, Version = Ref.Version };
                if (Error is not null)
                    status.Error = Error;
                return status;
            }
        }
    }

    private sealed record Snapshot(IReadOnlyDictionary<string, IMediaProvider> ByKey, IReadOnlyList<ProviderInfo> Infos, IReadOnlyList<ExtensionStatus> Statuses);
}
