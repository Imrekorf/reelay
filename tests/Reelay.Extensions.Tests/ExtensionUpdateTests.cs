namespace Reelay.Extensions.Tests;

/// <summary>The update check: refresh every repository, install auto-updates that reach no new hosts.</summary>
public sealed class ExtensionUpdateTests : IAsyncLifetime
{
    private readonly TestRepository _repository = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("rx-ext-").FullName;
    private Sandbox _sandbox = null!;
    private ExtensionsHarness _harness = null!;

    public async Task InitializeAsync()
    {
        _sandbox = await Sandbox.StartAsync(_folder);
        _harness = await ExtensionsHarness.CreateAsync(_sandbox, repository: _repository, folder: _folder);
        _repository.Publish("1.0.0");
        await _harness.AddRepositoryAsync(_repository);
        await _harness.InstallAsync("ping");
    }

    public async Task DisposeAsync()
    {
        await _harness.DisposeAsync();
        await _sandbox.DisposeAsync();
        _repository.Dispose();
    }

    [Fact]
    public async Task New_version_with_the_same_hosts_is_installed()
    {
        _repository.Publish("1.1.0");

        await _harness.CheckForUpdatesAsync();

        var installed = Assert.Single(await _harness.InstalledAsync());
        Assert.Equal("1.1.0", installed.Version);
        Assert.True(installed.IsLoaded, installed.Error);
        Assert.True(installed.AutoUpdate);
    }

    [Fact]
    public async Task New_version_that_reaches_new_hosts_waits_for_the_admin()
    {
        _repository.Publish("1.1.0", hosts: ["ping.example", "cdn.example"]);

        await _harness.CheckForUpdatesAsync();

        Assert.Equal("1.0.0", Assert.Single(await _harness.InstalledAsync()).Version);
        var offer = Assert.Single(await _harness.AvailableAsync());
        Assert.True(offer.UpdateAvailable);
        Assert.Equal(new[] { "cdn.example" }, offer.NewHosts);
    }

    [Fact]
    public async Task Auto_update_off_only_flags_the_update()
    {
        Assert.True(await _harness.SetAutoUpdateAsync("ping", false));
        _repository.Publish("1.1.0");

        await _harness.CheckForUpdatesAsync();

        var installed = Assert.Single(await _harness.InstalledAsync());
        Assert.Equal("1.0.0", installed.Version);
        Assert.False(installed.AutoUpdate);
        Assert.Equal("1.1.0", installed.LatestVersion);
    }

    [Fact]
    public async Task Failed_update_keeps_the_installed_version()
    {
        _repository.Publish("1.1.0");
        _repository.Files["extensions/ping-1.1.0.zip"] = TestRepository.Package("ping", "1.1.0", "Other.dll");

        await _harness.CheckForUpdatesAsync();

        var installed = Assert.Single(await _harness.InstalledAsync());
        Assert.Equal("1.0.0", installed.Version);
        Assert.True(installed.IsLoaded, installed.Error);
    }

    [Fact]
    public async Task Unreachable_repository_is_skipped()
    {
        _repository.Files.Remove("index.json");

        await _harness.CheckForUpdatesAsync();

        Assert.Equal("1.0.0", Assert.Single(await _harness.InstalledAsync()).Version);
    }

    [Fact]
    public async Task Auto_update_of_an_unknown_extension_is_not_found() =>
        Assert.False(await _harness.SetAutoUpdateAsync("unknown", true));
}
