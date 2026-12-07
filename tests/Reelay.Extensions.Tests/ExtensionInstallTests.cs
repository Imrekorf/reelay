using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reelay.Contracts;
using Reelay.Core.Data;
using Reelay.Extensions.Repositories;
using Reelay.Extensions.TestExtension;
using Reelay.Providers.Abstractions;

namespace Reelay.Extensions.Tests;

/// <summary>Signed repository → install → the real extension host loads it → calls go through the gateway.</summary>
public sealed class ExtensionInstallTests : IAsyncLifetime
{
    private readonly TestRepository _repository = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("rx-ext-").FullName;
    private Sandbox _sandbox = null!;
    private ExtensionsHarness _harness = null!;

    public async Task InitializeAsync()
    {
        _sandbox = await Sandbox.StartAsync(_folder);
        _harness = await ExtensionsHarness.CreateAsync(_sandbox, repository: _repository, folder: _folder);
    }

    public async Task DisposeAsync()
    {
        await _harness.DisposeAsync();
        await _sandbox.DisposeAsync();
        _repository.Dispose();
    }

    [Fact]
    public async Task Preview_shows_the_key_and_adding_requires_it()
    {
        _repository.Publish("1.0.0");

        var preview = await _harness.WithAsync(sp => sp.GetRequiredService<ExtensionRepositoryService>()
            .PreviewAsync(TestRepository.Url, null, CancellationToken.None));
        var unconfirmed = await Assert.ThrowsAsync<ExtensionException>(() => _harness.WithAsync(sp => sp.GetRequiredService<ExtensionRepositoryService>()
            .AddAsync(new AddExtensionRepositoryDto(TestRepository.Url, KeyId: "sha256:other"), CancellationToken.None)));
        var added = await _harness.AddRepositoryAsync(_repository);

        Assert.Equal(_repository.KeyId, preview.KeyId);
        Assert.Equal(1, preview.ExtensionCount);
        Assert.Contains("not the confirmed", unconfirmed.Message);
        Assert.Equal("Test repository", added.Name);
        Assert.Equal(1, added.Sequence);
    }

    [Fact]
    public async Task Installed_extension_is_loaded_and_resolves_through_the_gateway()
    {
        _repository.Publish("1.0.0");
        await _harness.AddRepositoryAsync(_repository);

        await _harness.InstallAsync("ping");

        var installed = Assert.Single(await _harness.InstalledAsync());
        Assert.True(installed.IsLoaded, installed.Error);
        Assert.Equal("1.0.0", installed.Version);
        var provider = Assert.Single(_harness.Registered);
        Assert.Equal(PingProvider.Key, provider.Descriptor.Key);

        var result = await provider.ResolveAsync(TestMedia.FightClub, _sandbox.Context(("BaseUrl", PingProvider.DefaultBaseUrl)), CancellationToken.None);
        Assert.Equal(ResolveOutcome.Success, result.Outcome);
        Assert.Equal("https://ping.example/stream/550", Assert.Single(_sandbox.Http.Requests).Url.ToString());
    }

    [Fact]
    public async Task Gateway_refuses_hosts_outside_the_extension_allowlist()
    {
        _repository.Publish("1.0.0", hosts: ["ping.example"]);
        await _harness.AddRepositoryAsync(_repository);
        await _harness.InstallAsync("ping");
        var provider = Assert.Single(_harness.Registered);

        var result = await provider.ResolveAsync(TestMedia.FightClub with { Title = "escape" },
            _sandbox.Context(("BaseUrl", PingProvider.DefaultBaseUrl)), CancellationToken.None);

        Assert.Equal(ResolveOutcome.Blocked, result.Outcome);
        Assert.Contains("elsewhere.example is not among the hosts", result.Detail);
        Assert.Empty(_sandbox.Http.Requests);
    }

    [Fact]
    public async Task Streams_are_checked_by_reelay_so_cdn_hosts_need_no_allowlist_entry()
    {
        _repository.Publish("1.0.0", hosts: ["ping.example"]);
        await _harness.AddRepositoryAsync(_repository);
        await _harness.InstallAsync("ping");
        var provider = Assert.Single(_harness.Registered);

        var result = await provider.ResolveAsync(TestMedia.FightClub, _sandbox.Context(("BaseUrl", PingProvider.DefaultBaseUrl)), CancellationToken.None);

        Assert.Equal(ResolveOutcome.Success, result.Outcome);
        Assert.Equal("ping.example", Assert.Single(_sandbox.Http.Requests).Url.Host);
        Assert.Equal(
            new[] { "https://cdn.example/echo/index.m3u8", "https://cdn.example/echo/seg0.ts" },
            _sandbox.Http.StreamChecks.Select(r => r.Url.ToString()));
        Assert.True(_sandbox.Http.LastAllowsHost!("ping.example"));
        Assert.False(_sandbox.Http.LastAllowsHost("cdn.example"));
    }

    [Fact]
    public async Task Streams_that_do_not_answer_are_dropped()
    {
        _repository.Publish("1.0.0");
        await _harness.AddRepositoryAsync(_repository);
        await _harness.InstallAsync("ping");
        _sandbox.Http.StreamsWork = false;

        var result = await Assert.Single(_harness.Registered)
            .ResolveAsync(TestMedia.FightClub, _sandbox.Context(("BaseUrl", PingProvider.DefaultBaseUrl)), CancellationToken.None);

        Assert.Equal(ResolveOutcome.Error, result.Outcome);
        Assert.Contains("none answered", result.Detail);
    }

    [Fact]
    public async Task Changed_base_url_setting_is_allowed()
    {
        _repository.Publish("1.0.0", hosts: ["ping.example"]);
        await _harness.AddRepositoryAsync(_repository);
        await _harness.InstallAsync("ping");
        var provider = Assert.Single(_harness.Registered);

        var result = await provider.ResolveAsync(TestMedia.FightClub, _sandbox.Context(("BaseUrl", "https://ping-mirror.example")), CancellationToken.None);

        Assert.Equal(ResolveOutcome.Success, result.Outcome);
    }

    [Fact]
    public async Task Update_replaces_the_version_and_removes_the_old_folder()
    {
        _repository.Publish("1.0.0");
        var added = await _harness.AddRepositoryAsync(_repository);
        await _harness.InstallAsync("ping");
        _repository.Publish("1.1.0", hosts: ["ping.example", "cdn.example"]);
        await _harness.RefreshAsync(added.Id);

        var offer = Assert.Single(await _harness.AvailableAsync());
        Assert.True(offer.UpdateAvailable);
        Assert.Equal(new[] { "cdn.example" }, offer.NewHosts);

        await _harness.InstallAsync("ping");

        var installed = Assert.Single(await _harness.InstalledAsync());
        Assert.Equal("1.1.0", installed.Version);
        Assert.True(installed.IsLoaded, installed.Error);
        Assert.False(Directory.Exists(_harness.Folders.Of("ping", "1.0.0")));
        Assert.True(Directory.Exists(_harness.Folders.Of("ping", "1.1.0")));
    }

    [Fact]
    public async Task Uninstall_removes_providers_and_files()
    {
        _repository.Publish("1.0.0");
        await _harness.AddRepositoryAsync(_repository);
        await _harness.InstallAsync("ping");

        Assert.True(await _harness.UninstallAsync("ping"));

        Assert.Empty(_harness.Registered);
        Assert.Empty(await _harness.InstalledAsync());
        Assert.False(Directory.Exists(Path.Combine(_harness.Folders.Root, "ping")));
    }

    [Fact]
    public async Task Tampered_package_is_refused_before_unpacking()
    {
        _repository.Publish("1.0.0");
        await _harness.AddRepositoryAsync(_repository);
        _repository.Files["extensions/ping-1.0.0.zip"] = TestRepository.Package("ping", "1.0.0", "Other.dll");

        var error = await Assert.ThrowsAsync<ExtensionException>(() => _harness.InstallAsync("ping"));

        Assert.Contains("does not match the signed index", error.Message);
        Assert.Empty(await _harness.InstalledAsync());
        Assert.False(Directory.Exists(Path.Combine(_harness.Folders.Root, "ping")));
    }

    [Fact]
    public async Task Incompatible_contract_is_refused()
    {
        _repository.Publish("1.0.0", abi: "2.0");
        await _harness.AddRepositoryAsync(_repository);

        Assert.False(Assert.Single(await _harness.AvailableAsync()).IsCompatible);
        var error = await Assert.ThrowsAsync<ExtensionException>(() => _harness.InstallAsync("ping"));
        Assert.Contains("needs provider contract 2.0", error.Message);
    }

    [Fact]
    public async Task Changed_files_are_not_loaded_until_reinstalled()
    {
        _repository.Publish("1.0.0");
        await _harness.AddRepositoryAsync(_repository);
        await _harness.InstallAsync("ping");
        var folder = _harness.Folders.Of("ping", "1.0.0");
        await File.AppendAllTextAsync(Path.Combine(folder, "extension.json"), " ");

        await using (var restarted = await ExtensionsHarness.CreateAsync(_sandbox, repository: _repository, folder: _folder))
        {
            await CopyDatabaseAsync(restarted);
            await restarted.Host.SyncAsync(CancellationToken.None);
            var installed = Assert.Single(await restarted.InstalledAsync());
            Assert.Contains("files changed", installed.Error);
            Assert.Empty(restarted.Registered);

            await restarted.InstallAsync("ping");
            Assert.True(Assert.Single(await restarted.InstalledAsync()).IsLoaded);
        }
    }

    [Fact]
    public async Task Providers_the_index_does_not_declare_are_ignored()
    {
        _repository.Publish("1.0.0", providerKey: "vidrock");
        await _harness.AddRepositoryAsync(_repository);

        await _harness.InstallAsync("ping");

        Assert.Empty(_harness.Registered);
    }

    [Fact]
    public async Task Checking_for_updates_flags_new_versions_without_installing_them()
    {
        _repository.Publish("1.0.0");
        await _harness.AddRepositoryAsync(_repository);
        await _harness.InstallAsync("ping");
        _repository.Publish("1.1.0");

        var refreshed = Assert.Single(await _harness.RefreshAllAsync());

        Assert.Null(refreshed.LastError);
        var offer = Assert.Single(await _harness.AvailableAsync());
        Assert.True(offer.UpdateAvailable);
        Assert.Equal("1.1.0", offer.Version);
        Assert.Equal("1.0.0", Assert.Single(await _harness.InstalledAsync()).Version);
    }

    [Fact]
    public async Task Older_index_is_refused_and_the_last_good_one_kept()
    {
        _repository.Publish("1.0.0").Publish("1.1.0");
        var added = await _harness.AddRepositoryAsync(_repository);
        _repository.Publish("1.2.0").WriteIndex(sequence: 1);

        var refreshed = await _harness.RefreshAsync(added.Id);

        Assert.Contains("possible replay", refreshed!.LastError);
        Assert.Equal(2, refreshed.Sequence);
        Assert.Equal("1.1.0", Assert.Single(await _harness.AvailableAsync()).Version);
    }

    [Fact]
    public async Task Index_signed_with_another_key_is_refused()
    {
        _repository.Publish("1.0.0");
        var added = await _harness.AddRepositoryAsync(_repository);
        _repository.RotateKey().Dispose();
        _repository.Publish("1.1.0");

        var refreshed = await _harness.RefreshAsync(added.Id);

        Assert.Contains("not signed with the repository's key", refreshed!.LastError);
        Assert.Equal("1.0.0", Assert.Single(await _harness.AvailableAsync()).Version);
    }

    [Fact]
    public async Task Announced_next_key_is_pinned_once_it_signs()
    {
        _repository.Publish("1.0.0");
        var added = await _harness.AddRepositoryAsync(_repository);
        using var next = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        _repository.NextKey = TestRepository.KeyIdOf(next);
        _repository.WriteIndex();
        await _harness.RefreshAsync(added.Id);
        _repository.RotateKey().Dispose();
        _repository.Key.ImportParameters(next.ExportParameters(includePrivateParameters: true));
        _repository.NextKey = null;
        _repository.Publish("1.1.0");

        var refreshed = await _harness.RefreshAsync(added.Id);

        Assert.Null(refreshed!.LastError);
        Assert.Equal(TestRepository.KeyIdOf(next), refreshed.KeyId);
        Assert.Equal("1.1.0", Assert.Single(await _harness.AvailableAsync()).Version);
    }

    [Fact]
    public async Task Repository_with_installed_extensions_cannot_be_removed()
    {
        _repository.Publish("1.0.0");
        var added = await _harness.AddRepositoryAsync(_repository);
        await _harness.InstallAsync("ping");

        await Assert.ThrowsAsync<ExtensionException>(() => _harness.WithAsync(sp =>
            sp.GetRequiredService<ExtensionRepositoryService>().RemoveAsync(added.Id, CancellationToken.None)));
        await _harness.UninstallAsync("ping");
        Assert.True(await _harness.WithAsync(sp => sp.GetRequiredService<ExtensionRepositoryService>().RemoveAsync(added.Id, CancellationToken.None)));
    }

    private async Task CopyDatabaseAsync(ExtensionsHarness target)
    {
        var (repositories, installed) = await _harness.WithAsync(async sp =>
        {
            var db = sp.GetRequiredService<ReelayDbContext>();
            return (await db.ExtensionRepositories.AsNoTracking().ToListAsync(), await db.InstalledExtensions.AsNoTracking().ToListAsync());
        });
        await target.WithAsync(async sp =>
        {
            var db = sp.GetRequiredService<ReelayDbContext>();
            db.ExtensionRepositories.AddRange(repositories);
            db.InstalledExtensions.AddRange(installed);
            return await db.SaveChangesAsync();
        });
    }
}
