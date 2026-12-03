using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Ini;
using Microsoft.Extensions.Configuration.Json;
using Reelay.Core.Security;

namespace Reelay.Api.Configuration;

/// <summary>Values resolved once at startup from the layers below the database.</summary>
public sealed record ReelayBootstrap(
    string DataDirectory,
    string ConfigFile,
    string ConnectionString,
    string KeyFile,
    SettingsCatalog Catalog,
    ISecretProtector Protector);

public static class ReelayConfiguration
{
    public const string ConfigPathVariable = "REELAY_CONFIG";
    public const string EnvironmentPrefix = "REELAY_";

    /// <summary>
    /// Layers, later wins: appsettings.json → config.ini → environment (Section__Key, then REELAY_Section__Key) →
    /// command line → database. Data directory, database and encryption key never come from the database;
    /// API keys only come from it.
    /// </summary>
    public static ReelayBootstrap AddReelayConfiguration(this IConfigurationManager configuration, string contentRoot)
    {
        var environmentIndex = configuration.AddPrefixedEnvironment();
        var configFile = ConfigFilePath(configuration, contentRoot);
        configuration.Sources.Insert(environmentIndex, IniSource(configFile));

        var bootstrap = ResolveBootstrap(configuration, contentRoot, configFile);
        configuration.Add(new DatabaseConfigurationSource(bootstrap.ConnectionString, bootstrap.Protector, bootstrap.Catalog.DatabaseOnlyKeys));
        return bootstrap;
    }

    /// <summary>Adds REELAY_ variables right above the plain environment source; returns the plain one's index.</summary>
    private static int AddPrefixedEnvironment(this IConfigurationBuilder builder)
    {
        var sources = builder.Sources;
        var index = IndexOfLast(sources, s => s is EnvironmentVariablesConfigurationSource { Prefix: null or "" });
        if (index < 0)
        {
            index = IndexOfLast(sources, s => s is JsonConfigurationSource) + 1;
            sources.Insert(index, new EnvironmentVariablesConfigurationSource());
        }

        sources.Insert(index + 1, new EnvironmentVariablesConfigurationSource { Prefix = EnvironmentPrefix });
        return index;
    }

    private static string ConfigFilePath(IConfiguration configuration, string contentRoot) =>
        configuration[ConfigPathVariable] is { Length: > 0 } path
            ? Path.GetFullPath(path, contentRoot)
            : Path.Combine(DataDirectory(configuration, contentRoot), "config.ini");

    private static IniConfigurationSource IniSource(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var source = new IniConfigurationSource { Path = path, Optional = true, ReloadOnChange = true };
        source.ResolveFileProvider();
        return source;
    }

    private static ReelayBootstrap ResolveBootstrap(IConfiguration configuration, string contentRoot, string configFile)
    {
        var dataDirectory = DataDirectory(configuration, contentRoot);
        var connectionString = Configured(configuration, "Database:ConnectionString")
                               ?? $"Data Source={Path.Combine(dataDirectory, "reelay.db")}";
        var keyFile = Path.GetFullPath(Configured(configuration, "Security:KeyFile") ?? Path.Combine(dataDirectory, "reelay.key"), contentRoot);
        var key = AesGcmSecretProtector.LoadOrCreateKey(configuration["Security:EncryptionKey"], keyFile);
        return new ReelayBootstrap(dataDirectory, configFile, connectionString, keyFile, SettingsCatalog.Discover(), new AesGcmSecretProtector(key));
    }

    private static string DataDirectory(IConfiguration configuration, string contentRoot)
    {
        var path = Path.GetFullPath(Configured(configuration, "App:DataDirectory") ?? "data", contentRoot);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string? Configured(IConfiguration configuration, string key) =>
        configuration[key] is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static int IndexOfLast(IList<IConfigurationSource> sources, Func<IConfigurationSource, bool> predicate)
    {
        for (var i = sources.Count - 1; i >= 0; i--)
            if (predicate(sources[i]))
                return i;
        return -1;
    }
}
