using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reelay.Contracts;
using Reelay.Core;
using Reelay.Core.Data;
using Reelay.Core.Entities;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Engine.Tests;

/// <summary>Core services on a shared in-memory SQLite database with fake providers/downloader/importer.</summary>
public sealed class TestHost : IAsyncDisposable
{
    private readonly SqliteConnection _keepAlive;
    public ServiceProvider Services { get; }
    public FakeDownloader Downloader { get; } = new();
    public FakeValidator Validator { get; } = new();
    public FakeImporter Importer { get; } = new();
    public FakeInventory Inventory { get; } = new();
    public FakeMetadata Metadata { get; } = new();
    public ManualTime Time { get; } = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
    public string Root { get; }

    public TestHost(IEnumerable<IMediaProvider> providers, Dictionary<string, string?>? settings = null)
    {
        Root = Path.Combine(Path.GetTempPath(), "reelay-tests", Guid.NewGuid().ToString("N"));
        var connectionString = $"Data Source=reelay-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(connectionString);
        _keepAlive.Open();

        var config = new Dictionary<string, string?>
        {
            ["Library:RootPath"] = Root,
            ["Selection:HedgeAfterSeconds"] = "0",
            ["Selection:ResolveTimeoutSeconds"] = "10",
            ["Selection:LookAhead"] = "false",
            ["Queue:MaxAttempts"] = "3",
            ["Queue:RetryDelayMinutes"] = "15",
        };
        foreach (var (k, v) in settings ?? [])
            config[k] = v;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(config).Build();

        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton<IConfiguration>(configuration);
        services.AddDbContext<ReelayDbContext>(o => o.UseSqlite(connectionString));
        services.AddSingleton<TimeProvider>(Time);
        services.AddReelayCore(configuration);
        services.RemoveAll<IHostedService>();
        services.Replace(ServiceDescriptor.Singleton<IMediaDownloader>(Downloader));
        services.Replace(ServiceDescriptor.Singleton<IMediaValidator>(Validator));
        services.AddSingleton<ILibraryImporter>(Importer);
        services.AddSingleton<ILibraryInventory>(Inventory);
        services.AddSingleton<IMetadataService>(Metadata);
        services.AddSingleton<IProviderHttp, FakeHttp>();
        services.AddSingleton<IPublicNetworkGuard>(new FakeNetworkGuard());
        foreach (var p in providers)
            services.AddSingleton(p);
        Services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        using var scope = Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ReelayDbContext>().Database.EnsureCreated();
    }

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    public async Task<T> WithDbAsync<T>(Func<ReelayDbContext, Task<T>> action)
    {
        using var scope = Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<ReelayDbContext>());
    }

    public Task WithDbAsync(Func<ReelayDbContext, Task> action) => WithDbAsync(async db => { await action(db); return 0; });

    public async Task<MediaRequest> AddRequestAsync(MediaKind kind, int episodes = 1, string? preferred = null, string? sticky = null, IEnumerable<string>? allowed = null)
    {
        var request = new MediaRequest
        {
            Kind = kind, TmdbId = 100, Title = "Test", Year = 2020, RuntimeMinutes = 40,
            PreferredProviderKey = preferred, StickyProviderKey = sticky, AllowedProviderKeys = allowed?.ToList() ?? [],
            CreatedAt = Time.GetUtcNow(),
        };
        for (var e = 1; e <= (kind == MediaKind.Movie ? 1 : episodes); e++)
        {
            request.Jobs.Add(new DownloadJob
            {
                Season = kind == MediaKind.Tv ? 1 : null,
                Episode = kind == MediaKind.Tv ? e : null,
                SortOrder = kind == MediaKind.Tv ? 1000 + e : 0,
                CreatedAt = Time.GetUtcNow(),
            });
        }
        await WithDbAsync(async db => { db.Requests.Add(request); await db.SaveChangesAsync(); });
        return request;
    }

    public async Task ProcessAsync(Guid jobId, CancellationToken ct = default)
    {
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<Reelay.Core.Engine.Queue.JobProcessor>().ProcessAsync(jobId, ct);
    }

    public async Task ResolveExistingAsync(Guid requestId, bool replace)
    {
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IRequestService>().ResolveExistingAsync(requestId, null, replace, default);
    }

    public Task<DownloadJob> GetJobAsync(Guid id) =>
        WithDbAsync(db => db.Jobs.AsNoTracking().Include(j => j.Request).FirstAsync(j => j.Id == id));

    public Task<List<ProviderAttempt>> GetAttemptsAsync(Guid? jobId = null) =>
        WithDbAsync(db => db.Attempts.AsNoTracking().Where(a => jobId == null || a.JobId == jobId).OrderBy(a => a.Id).ToListAsync());

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        _keepAlive.Dispose();
        try { Directory.Delete(Root, true); } catch (DirectoryNotFoundException) { }
    }
}

public sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

public static class Streams
{
    public static ResolvedStream Hls(string name, int? height = 1080, DateTimeOffset? expires = null) =>
        new() { Url = new Uri($"https://cdn.example/{name}/index.m3u8"), Height = height, ExpiresAt = expires, Label = name };
}

public sealed class FakeProvider(string key, Func<MediaRef, int, CancellationToken, Task<ResolveResult>> resolve, bool movies = true, bool tv = true) : IMediaProvider
{
    private int _calls;
    public List<MediaRef> Calls { get; } = [];

    public ProviderDescriptor Descriptor { get; } = new()
    {
        Key = key, DisplayName = key.ToUpperInvariant(), SupportsMovies = movies, SupportsTv = tv,
        Settings = [new ProviderSettingDefinition("BaseUrl", "Base URL", $"https://{key}.example"), new ProviderSettingDefinition("Token", "Token", null, IsSecret: true)],
    };

    public static FakeProvider Ok(string key, int height = 1080) =>
        new(key, (m, _, _) => Task.FromResult(ResolveResult.Found(Streams.Hls($"{key}-{m.Episode}", height))));

    public static FakeProvider Failing(string key, ResolveOutcome outcome = ResolveOutcome.Blocked) =>
        new(key, (_, _, _) => Task.FromResult(ResolveResult.Fail(outcome, "nope")));

    public Task<AvailabilityResult> CheckAvailabilityAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken) =>
        Task.FromResult(AvailabilityResult.Yes);

    public Task<ResolveResult> ResolveAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        lock (Calls)
            Calls.Add(media);
        return resolve(media, Interlocked.Increment(ref _calls), cancellationToken);
    }
}

public sealed class FakeDownloader : IMediaDownloader
{
    public List<DownloadSpec> Calls { get; } = [];

    /// <summary>Return null to succeed (a small file is written).</summary>
    public Func<DownloadSpec, int, DownloadResult?> Behaviour { get; set; } = (_, _) => null;

    public Task<DownloadResult> DownloadAsync(DownloadSpec spec, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
    {
        int n;
        lock (Calls) { Calls.Add(spec); n = Calls.Count; }
        var failure = Behaviour(spec, n);
        if (failure is not null)
            return Task.FromResult(failure);
        Directory.CreateDirectory(spec.OutputDirectory);
        var path = Path.Combine(spec.OutputDirectory, spec.FileNameWithoutExtension + ".mkv");
        File.WriteAllBytes(path, new byte[1000]);
        progress?.Report(new DownloadProgress(1, 1000, 1000, 500, TimeSpan.Zero));
        return Task.FromResult(new DownloadResult(true, path, [], DownloadFailure.None, 1, 1000, TimeSpan.FromSeconds(2), null));
    }

    public static DownloadResult Fail(DownloadFailure failure, double progress = 0) =>
        new(false, null, [], failure, progress, null, TimeSpan.FromSeconds(1), failure.ToString());
}

public sealed class FakeValidator : IMediaValidator
{
    public Func<string, ValidationResult?>? Behaviour { get; set; }

    public Task<ValidationResult> ValidateAsync(string path, ExpectedRuntime? expected, CancellationToken cancellationToken) =>
        Task.FromResult(Behaviour?.Invoke(path) ?? new ValidationResult(true,
            new MediaFileInfo(TimeSpan.FromMinutes(40), 1920, 1080, "h264", "aac", ["en"], 1000), null));
}

public sealed class FakeImporter : ILibraryImporter
{
    public List<ImportItem> Calls { get; } = [];
    public Func<ImportItem, int, ImportResult>? Behaviour { get; set; }

    public Task<ImportResult> ImportAsync(ImportItem item, CancellationToken cancellationToken)
    {
        int n;
        lock (Calls) { Calls.Add(item); n = Calls.Count; }
        return Task.FromResult(Behaviour?.Invoke(item, n) ?? new ImportResult(true, "/library/" + Path.GetFileName(item.VideoPath), null));
    }
}

public sealed class FakeInventory : ILibraryInventory
{
    public Dictionary<LibraryItem, string> Existing { get; } = [];

    public Task<IReadOnlyDictionary<LibraryItem, string>> FindExistingAsync(MediaKind kind, int tmdbId, string title, int? year, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<LibraryItem, string>>(Existing);
}

public sealed class FakeMetadata : IMetadataService
{
    public MediaDetailsDto? Details { get; set; }
    public Task<IReadOnlyList<SearchResultDto>> SearchAsync(string query, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<SearchResultDto>>([]);
    public Task<MediaDetailsDto?> GetDetailsAsync(MediaKind kind, int tmdbId, CancellationToken cancellationToken) => Task.FromResult(Details);
    public Task<IReadOnlyList<SearchResultDto>> GetTrendingAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<SearchResultDto>>([]);
    public Task<IReadOnlyList<SearchResultDto>> GetPopularAsync(MediaKind kind, int page, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<SearchResultDto>>([]);
    public Task<IReadOnlyList<GenreDto>> GetGenresAsync(MediaKind kind, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<GenreDto>>([]);
    public Task<IReadOnlyList<SearchResultDto>> GetByGenresAsync(MediaKind kind, IReadOnlyList<int> genreIds, DiscoverSortDto sort, DateOnly? from, DateOnly? to, int page, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<SearchResultDto>>([]);
    public Task<IReadOnlyList<SearchResultDto>> GetByGenreAsync(MediaKind kind, int genreId, int page, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<SearchResultDto>>([]);
}

/// <summary>Every host is public except those in <see cref="LocalHosts"/>.</summary>
public sealed class FakeNetworkGuard(params string[] localHosts) : IPublicNetworkGuard
{
    public HashSet<string> LocalHosts { get; } = new(localHosts, StringComparer.OrdinalIgnoreCase);

    public Task<bool> IsPublicHostAsync(string host, CancellationToken cancellationToken) => Task.FromResult(!LocalHosts.Contains(host));
}

public sealed class FakeHttp : IProviderHttp
{
    public string UserAgent => "test";
    public string? ImpersonationTarget => null;
    public Task<ProviderHttpResponse> SendAsync(ProviderHttpRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new ProviderHttpResponse { StatusCode = HttpStatusCode.NotFound });
}
