namespace Reelay.Api.Configuration;

/// <summary>All settings of the option classes in the Reelay assemblies, looked up by key.</summary>
public sealed class SettingsCatalog
{
    /// <summary>Read once at startup; never loaded from or saved to the database. A trailing ':' marks a prefix.</summary>
    private static readonly IReadOnlyList<string> BootstrapKeys = ["App:DataDirectory", "Database:", "Security:", "Auth:", "Api:", "Extensions:HostSocket", "Extensions:GatewaySocket", "Extensions:Directory"];

    private readonly Dictionary<string, SettingDescriptor> _byKey = new(StringComparer.OrdinalIgnoreCase);

    public SettingsCatalog(IEnumerable<SettingDescriptor> settings)
    {
        All = settings.OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var setting in All)
            _byKey.TryAdd(setting.Key, setting);
    }

    public IReadOnlyList<SettingDescriptor> All { get; }

    public static SettingsCatalog Discover() => new(OptionsDiscovery.DiscoverSettings(OptionsDiscovery.ReelayAssemblies()));

    public IReadOnlyList<string> DatabaseOnlyKeys => All.Where(s => s.IsDatabaseOnly).Select(s => s.Key).ToList();

    public SettingDescriptor? Find(string key) => _byKey.GetValueOrDefault(NormalizeKey(key));

    public static bool IsBootstrapKey(string key) => BootstrapKeys.Any(b => b.EndsWith(':')
        ? key.StartsWith(b, StringComparison.OrdinalIgnoreCase)
        : string.Equals(key, b, StringComparison.OrdinalIgnoreCase));

    /// <summary>Accepts "Tmdb:ApiKey", "Tmdb__ApiKey" and "Tmdb.ApiKey".</summary>
    private static string NormalizeKey(string key) => key.Trim().Replace("__", ":").Replace('.', ':');
}
