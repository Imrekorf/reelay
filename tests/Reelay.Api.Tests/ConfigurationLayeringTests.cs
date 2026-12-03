using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reelay.Api.Configuration;
using Reelay.Core.Options;

namespace Reelay.Api.Tests;

public sealed class ConfigurationLayeringTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly string _section = "Layer" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<string> _envVars = [];

    public void Dispose()
    {
        foreach (var name in _envVars)
            Environment.SetEnvironmentVariable(name, null);
        _dir.Dispose();
    }

    private void SetEnv(string name, string value)
    {
        _envVars.Add(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    private (ConfigurationManager Config, ReelayBootstrap Bootstrap, SettingsStore Store, TestDbContextFactory Db) Create()
    {
        var config = new ConfigurationManager();
        config.AddInMemoryCollection(new Dictionary<string, string?> { ["App:DataDirectory"] = _dir.Path });
        config.AddEnvironmentVariables(); // like WebApplication.CreateBuilder
        var bootstrap = config.AddReelayConfiguration(_dir.Path);

        var db = new TestDbContextFactory(bootstrap.ConnectionString);
        db.Migrate();
        config.ReloadDatabaseLayer();
        var store = new SettingsStore(db, bootstrap.Protector, config, TimeProvider.System);
        return (config, bootstrap, store, db);
    }

    [Fact]
    public async Task Ini_is_overridden_by_env_which_is_overridden_by_database_and_reset_restores()
    {
        File.WriteAllText(_dir.File("config.ini"), $"""
            [{_section}]
            IniOnly = from-ini
            IniAndEnv = from-ini
            """);
        SetEnv($"{_section}__IniAndEnv", "from-env");
        SetEnv($"REELAY_{_section}__PrefixedEnv", "from-reelay-env");

        var (config, _, store, _) = Create();

        Assert.Equal("from-ini", config[$"{_section}:IniOnly"]);
        Assert.Equal("from-env", config[$"{_section}:IniAndEnv"]);
        Assert.Equal("from-reelay-env", config[$"{_section}:PrefixedEnv"]);
        Assert.Equal("ConfigFile", config.SourceOf($"{_section}:IniOnly", false));
        Assert.Equal("Environment", config.SourceOf($"{_section}:IniAndEnv", false));

        await store.SetAsync($"{_section}:IniOnly", "from-db", false, "tester", default);
        await store.SetAsync($"{_section}:IniAndEnv", "from-db", false, "tester", default);
        Assert.Equal("from-db", config[$"{_section}:IniOnly"]);
        Assert.Equal("from-db", config[$"{_section}:IniAndEnv"]);
        Assert.Equal("Database", config.SourceOf($"{_section}:IniOnly", false));

        await store.ResetAsync($"{_section}:IniOnly", default);
        await store.ResetAsync($"{_section}:IniAndEnv", default);
        Assert.Equal("from-ini", config[$"{_section}:IniOnly"]);
        Assert.Equal("from-env", config[$"{_section}:IniAndEnv"]);
    }

    [Fact]
    public async Task Options_monitor_sees_database_changes()
    {
        File.WriteAllText(_dir.File("config.ini"), "[Selection]\nMinHeight = 480\n");
        var (config, _, store, _) = Create();
        using var services = new ServiceCollection()
            .AddOptions()
            .Configure<SelectionOptions>(config.GetSection(SelectionOptions.Section))
            .BuildServiceProvider();
        var monitor = services.GetRequiredService<IOptionsMonitor<SelectionOptions>>();
        Assert.Equal(480, monitor.CurrentValue.MinHeight);

        await store.SetAsync("Selection:MinHeight", "1080", false, null, default);
        Assert.Equal(1080, monitor.CurrentValue.MinHeight);

        await store.ResetAsync("Selection:MinHeight", default);
        Assert.Equal(480, monitor.CurrentValue.MinHeight);
    }

    [Fact]
    public async Task Secret_is_encrypted_in_the_table_and_plaintext_in_configuration()
    {
        var (config, _, store, db) = Create();

        await store.SetAsync("Tmdb:ApiKey", "s3cret-value", isSecret: true, "admin", default);

        await using var context = db.CreateDbContext();
        var row = await context.Settings.AsNoTracking().SingleAsync(s => s.Key == "Tmdb:ApiKey");
        Assert.True(row.IsSecret);
        Assert.StartsWith("enc:v1:", row.Value);
        Assert.DoesNotContain("s3cret-value", row.Value);
        Assert.Equal("admin", row.UpdatedBy);

        Assert.Equal("s3cret-value", config["Tmdb:ApiKey"]);
        Assert.Equal("s3cret-value", (await store.GetOverridesAsync(default))["Tmdb:ApiKey"]);
    }

    [Fact]
    public async Task Api_keys_are_only_read_from_the_database()
    {
        File.WriteAllText(_dir.File("config.ini"), "[Radarr]\nApiKey = from-ini\nBaseUrl = http://radarr:7878\n");
        SetEnv("Tmdb__BearerToken", "from-env");
        SetEnv("REELAY_Omdb__ApiKey", "from-reelay-env");

        var (config, _, store, _) = Create();

        Assert.Null(config["Radarr:ApiKey"]);
        Assert.Null(config["Tmdb:BearerToken"]);
        Assert.Null(config["Omdb:ApiKey"]);
        Assert.Equal("http://radarr:7878", config["Radarr:BaseUrl"]);
        Assert.Equal("Default", config.SourceOf("Radarr:ApiKey", false));
        Assert.Equal(["Omdb:ApiKey", "Radarr:ApiKey", "Tmdb:BearerToken"], config.IgnoredDatabaseOnlyKeys());

        await store.SetAsync("Radarr:ApiKey", "from-db", isSecret: true, "admin", default);
        Assert.Equal("from-db", config["Radarr:ApiKey"]);
        Assert.Equal("Database", config.SourceOf("Radarr:ApiKey", false));

        await store.ResetAsync("Radarr:ApiKey", default);
        Assert.Null(config["Radarr:ApiKey"]);
    }

    [Fact]
    public void Bootstrap_secrets_still_come_from_the_environment()
    {
        var key = Convert.ToBase64String(new byte[32]);
        SetEnv("Security__EncryptionKey", key);
        var (config, _, _, _) = Create();
        Assert.Equal(key, config["Security:EncryptionKey"]);
    }

    [Fact]
    public async Task List_values_are_comma_separated_and_the_highest_layer_replaces_the_list()
    {
        File.WriteAllText(_dir.File("config.ini"), "[Downloader]\nSubtitleLanguages = en, de, fr\nPreferredAudioLanguages:0 = de\nPreferredAudioLanguages:1 = en\n");
        var (config, bootstrap, store, _) = Create();
        using var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(config)
            .Configure<DownloaderOptions>(config.GetSection(DownloaderOptions.Section))
            .AddListOptionsSupport(bootstrap.Catalog)
            .BuildServiceProvider();
        var monitor = services.GetRequiredService<IOptionsMonitor<DownloaderOptions>>();
        Assert.Equal(["en", "de", "fr"], monitor.CurrentValue.SubtitleLanguages);
        Assert.Equal(["de", "en"], monitor.CurrentValue.PreferredAudioLanguages);

        await store.SetAsync("Downloader:SubtitleLanguages", "nl", false, null, default);
        await store.SetAsync("Downloader:PreferredAudioLanguages", "fr", false, null, default);
        Assert.Equal(["nl"], monitor.CurrentValue.SubtitleLanguages);
        Assert.Equal(["fr"], monitor.CurrentValue.PreferredAudioLanguages);
        Assert.Equal("Database", config.SourceOf("Downloader:SubtitleLanguages", isList: true));

        await store.ResetAsync("Downloader:PreferredAudioLanguages", default);
        Assert.Equal(["de", "en"], monitor.CurrentValue.PreferredAudioLanguages);
    }

    [Fact]
    public async Task Bootstrap_keys_are_never_read_from_the_database()
    {
        var (config, bootstrap, store, _) = Create();
        await store.SetAsync("App:DataDirectory", "/elsewhere", false, null, default);
        await store.SetAsync("Auth:Enabled", "false", false, null, default);
        Assert.Equal(_dir.Path, config["App:DataDirectory"]);
        Assert.Null(config["Auth:Enabled"]);
        Assert.True(File.Exists(bootstrap.KeyFile));
    }

    [Fact]
    public void Config_file_path_comes_from_REELAY_CONFIG()
    {
        var custom = _dir.File("custom/settings.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(custom)!);
        File.WriteAllText(custom, $"[{_section}]\nValue = custom\n");
        var config = new ConfigurationManager();
        config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["App:DataDirectory"] = _dir.File("data"),
            [ReelayConfiguration.ConfigPathVariable] = custom,
        });
        var bootstrap = config.AddReelayConfiguration(_dir.Path);

        Assert.Equal(custom, bootstrap.ConfigFile);
        Assert.Equal("custom", config[$"{_section}:Value"]);
        Assert.True(Directory.Exists(_dir.File("data")));
        Assert.Contains(_dir.File("data/reelay.db"), bootstrap.ConnectionString);
    }
}
