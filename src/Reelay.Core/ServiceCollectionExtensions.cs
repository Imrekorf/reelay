using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reelay.Core.Engine.Download;
using Reelay.Core.Engine.Queue;
using Reelay.Core.Engine.Scoring;
using Reelay.Core.Engine.Selection;
using Reelay.Core.Engine.Validation;
using Reelay.Core.Options;
using Reelay.Core.Providers;
using Reelay.Core.Requests;
using Reelay.Core.Services;

namespace Reelay.Core;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Options, engine, queue worker, provider registry/catalog, request service. The host registers the
    /// DbContext (scoped <c>ReelayDbContext</c>), ISecretProtector, ISettingsStore, IMetadataService,
    /// ILibraryImporter, ILibraryInventory, IProviderHttp and IPublicNetworkGuard. Providers come from extensions.
    /// </summary>
    public static IServiceCollection AddReelayCore(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AppOptions>(configuration.GetSection(AppOptions.Section));
        services.Configure<LibraryOptions>(configuration.GetSection(LibraryOptions.Section));
        services.Configure<ImportOptions>(configuration.GetSection(ImportOptions.Section));
        services.Configure<DownloaderOptions>(configuration.GetSection(DownloaderOptions.Section));
        services.Configure<QueueOptions>(configuration.GetSection(QueueOptions.Section));
        services.Configure<SelectionOptions>(configuration.GetSection(SelectionOptions.Section));
        services.Configure<ScoringOptions>(configuration.GetSection(ScoringOptions.Section));
        services.Configure<ValidationOptions>(configuration.GetSection(ValidationOptions.Section));
        services.Configure<ProvidersOptions>(configuration.GetSection(ProvidersOptions.Section));
        services.Configure<SearchOptions>(configuration.GetSection(SearchOptions.Section));

        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient(SubtitleFetcher.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(60));

        // Singletons: in-memory state and things that open their own DbContext scopes.
        services.TryAddSingleton<IProviderRegistry, ProviderRegistry>();
        services.TryAddSingleton<IProviderScorer, ProviderScorer>();
        services.TryAddSingleton<IAttemptRecorder, AttemptRecorder>();
        services.TryAddSingleton<IQueueSignal, QueueSignal>();
        services.TryAddSingleton<IJobProgressTracker, JobProgressTracker>();
        services.TryAddSingleton<RunningJobs>();
        services.TryAddSingleton<LookAheadCache>();
        services.TryAddSingleton<SourceCacheStore>();
        services.TryAddSingleton<RequestStatusUpdater>();
        services.TryAddSingleton<StreamSanitizer>();
        services.TryAddSingleton<ProviderResolver>();
        services.TryAddSingleton<HedgedResolver>();
        services.TryAddSingleton<StreamChooser>();
        services.TryAddSingleton<LookAheadRunner>();
        services.TryAddSingleton<StagingArea>();
        services.TryAddSingleton<SubtitleFetcher>();
        services.TryAddSingleton<IMediaDownloader, YtDlpDownloader>();
        services.TryAddSingleton<IMediaValidator, FfprobeValidator>();

        // Scoped: use the request's DbContext.
        services.TryAddScoped<ISelectionPlanner, SelectionPlanner>();
        services.TryAddScoped<JobProcessor>();
        services.TryAddScoped<IRequestService, RequestService>();
        services.TryAddScoped<ISourceCheckService, SourceCheckService>();
        services.TryAddScoped<IProviderCatalog, ProviderCatalog>();

        services.AddHostedService<QueueWorker>();
        return services;
    }
}
