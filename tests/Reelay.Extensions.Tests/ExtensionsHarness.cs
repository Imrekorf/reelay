using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reelay.Contracts;
using Reelay.Core.Data;
using Reelay.Core.Security;
using Reelay.Core.Services;
using Reelay.Extensions.Installing;
using Reelay.Extensions.Repositories;
using Reelay.Providers.Abstractions;

namespace Reelay.Extensions.Tests;

/// <summary>
/// The API side of extensions on an in-memory database and a temp extensions directory, talking to a real
/// <see cref="Sandbox"/> whose host loads from that directory; repositories come from <see cref="TestRepository"/>.
/// </summary>
internal sealed class ExtensionsHarness : IAsyncDisposable
{
    private readonly SqliteConnection _keepAlive;
    private readonly ServiceProvider _services;

    private ExtensionsHarness(SqliteConnection keepAlive, ServiceProvider services, ExtensionFolders folders)
    {
        _keepAlive = keepAlive;
        _services = services;
        Folders = folders;
    }

    public ExtensionFolders Folders { get; }
    public FakeTimeProvider Time => _services.GetRequiredService<FakeTimeProvider>();
    public IExtensionHostSync Host => _services.GetRequiredService<IExtensionHostSync>();

    /// <summary>The providers the connector last registered.</summary>
    public IReadOnlyList<IMediaProvider> Registered { get; private set; } = [];

    public static async Task<ExtensionsHarness> CreateAsync(
        Sandbox sandbox, IProviderRegistry? registry = null, TestRepository? repository = null, string? folder = null, bool allowSideloading = false)
    {
        var keepAlive = new SqliteConnection($"Data Source=rx-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        await keepAlive.OpenAsync();
        var folders = new ExtensionFolders(folder ?? Directory.CreateTempSubdirectory("rx-ext-").FullName);
        registry ??= Substitute.For<IProviderRegistry>();

        var services = new ServiceCollection()
            .AddLogging()
            .AddDbContext<ReelayDbContext>(o => o.UseSqlite(keepAlive.ConnectionString))
            .AddSingleton<ISecretProtector>(new AesGcmSecretProtector(RandomNumberGenerator.GetBytes(32)))
            .AddSingleton(new FakeTimeProvider(DateTimeOffset.Parse("2026-12-06T12:00:00Z")))
            .AddSingleton<TimeProvider>(sp => sp.GetRequiredService<FakeTimeProvider>())
            .AddSingleton(folders)
            .AddSingleton<InstalledExtensions>()
            .AddSingleton<ExtensionLock>()
            .AddSingleton<RepositoryClient>()
            .AddSingleton<RepositoryAccess>()
            .AddScoped<ExtensionRepositoryService>()
            .AddScoped<ExtensionInstaller>()
            .AddScoped<ExtensionCatalog>()
            .AddScoped<ExtensionUpdater>()
            .AddSingleton(Factory(repository))
            .AddSingleton(sandbox.Client)
            .AddSingleton(sandbox.Calls)
            .AddSingleton(registry)
            .AddSingleton(Substitute.For<IProviderScorer>())
            .AddSingleton<ExtensionHostConnector>()
            .AddSingleton<IExtensionHostSync>(sp => sp.GetRequiredService<ExtensionHostConnector>());
        services.Configure<ExtensionsOptions>(o => o.AllowSideloading = allowSideloading);

        var provider = services.BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ReelayDbContext>().Database.EnsureCreatedAsync();
        var harness = new ExtensionsHarness(keepAlive, provider, folders);
        registry.When(r => r.ReplaceExtensionProviders(Arg.Any<IReadOnlyList<IMediaProvider>>()))
            .Do(call => harness.Registered = call.Arg<IReadOnlyList<IMediaProvider>>());
        return harness;
    }

    public async Task<T> WithAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = _services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    public Task<ExtensionRepositoryDto> AddRepositoryAsync(TestRepository repository) =>
        WithAsync(sp => sp.GetRequiredService<ExtensionRepositoryService>()
            .AddAsync(new AddExtensionRepositoryDto(TestRepository.Url, KeyId: repository.KeyId), CancellationToken.None));

    public Task<ExtensionRepositoryDto?> RefreshAsync(Guid id) =>
        WithAsync(sp => sp.GetRequiredService<ExtensionRepositoryService>().RefreshAsync(id, CancellationToken.None));

    public Task InstallAsync(string id) =>
        WithAsync(async sp =>
        {
            await sp.GetRequiredService<ExtensionInstaller>().InstallAsync(id, CancellationToken.None);
            return true;
        });

    public Task CheckForUpdatesAsync() =>
        WithAsync(async sp =>
        {
            await sp.GetRequiredService<ExtensionUpdater>().CheckAsync(CancellationToken.None);
            return true;
        });

    public Task<bool> SetAutoUpdateAsync(string id, bool enabled) =>
        WithAsync(sp => sp.GetRequiredService<ExtensionInstaller>().SetAutoUpdateAsync(id, enabled, CancellationToken.None));

    public Task<bool> UninstallAsync(string id) =>
        WithAsync(sp => sp.GetRequiredService<ExtensionInstaller>().UninstallAsync(id, CancellationToken.None));

    public Task<IReadOnlyList<InstalledExtensionDto>> InstalledAsync() =>
        WithAsync(sp => sp.GetRequiredService<ExtensionCatalog>().ListInstalledAsync(CancellationToken.None));

    public Task<IReadOnlyList<AvailableExtensionDto>> AvailableAsync() =>
        WithAsync(sp => sp.GetRequiredService<ExtensionCatalog>().ListAvailableAsync(CancellationToken.None));

    private static IHttpClientFactory Factory(TestRepository? repository)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => repository?.CreateClient() ?? new HttpClient());
        return factory;
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _keepAlive.DisposeAsync();
        if (Directory.Exists(Folders.Root))
            Directory.Delete(Folders.Root, recursive: true);
    }
}
