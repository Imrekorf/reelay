using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Ini;

namespace Reelay.Api.Configuration;

/// <summary>Questions about the individual configuration layers rather than the merged view.</summary>
public static class ConfigurationLayers
{
    public const string Default = "Default";
    public const string ConfigFile = "ConfigFile";
    public const string Environment = "Environment";
    public const string Database = "Database";

    /// <summary>Re-reads the database layer; IOptionsMonitor then sees the new values.</summary>
    public static void ReloadDatabaseLayer(this IConfiguration configuration)
    {
        foreach (var provider in Providers(configuration).OfType<DatabaseConfigurationProvider>())
            provider.Reload();
    }

    public static IEnumerable<string> DatabaseLayerErrors(this IConfiguration configuration) =>
        Providers(configuration).OfType<DatabaseConfigurationProvider>().SelectMany(p => p.Errors);

    /// <summary>Database-only keys that config.ini or the environment still set; their values are ignored.</summary>
    public static IEnumerable<string> IgnoredDatabaseOnlyKeys(this IConfiguration configuration)
    {
        var providers = Providers(configuration).ToList();
        return providers.OfType<DatabaseConfigurationProvider>()
            .SelectMany(db => db.DatabaseOnlyKeys)
            .Where(key => providers.Any(p => p is not DatabaseConfigurationProvider && p.TryGet(key, out var value) && !string.IsNullOrEmpty(value)))
            .Order(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The highest layer that sets <paramref name="key"/> as a value or (for lists) as indexed children.</summary>
    public static IConfigurationProvider? HighestProviderOf(this IConfiguration configuration, string key, bool includeChildren) =>
        Providers(configuration).Reverse().FirstOrDefault(p =>
            p.TryGet(key, out var value) && value is not null || includeChildren && p.GetChildKeys([], key).Any());

    public static string SourceOf(this IConfiguration configuration, string key, bool isList)
    {
        if (DatabaseOwnerOf(configuration, key) is { } owner)
            return owner.HasOverride(key) ? Database : Default;

        return configuration.HighestProviderOf(key, isList) switch
        {
            DatabaseConfigurationProvider => Database,
            IniConfigurationProvider => ConfigFile,
            EnvironmentVariablesConfigurationProvider or CommandLineConfigurationProvider => Environment,
            _ => Default, // appsettings.json, in-memory, or nothing at all
        };
    }

    private static DatabaseConfigurationProvider? DatabaseOwnerOf(IConfiguration configuration, string key) =>
        Providers(configuration).OfType<DatabaseConfigurationProvider>().FirstOrDefault(p => p.IsDatabaseOnly(key));

    private static IEnumerable<IConfigurationProvider> Providers(IConfiguration configuration) =>
        configuration is IConfigurationRoot root ? root.Providers : [];
}
