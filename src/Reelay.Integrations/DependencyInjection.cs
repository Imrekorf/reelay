using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Integrations.Arr;
using Reelay.Integrations.Bazarr;
using Reelay.Integrations.Health;
using Reelay.Integrations.Http;
using Reelay.Integrations.Jellyfin;
using Reelay.Integrations.Library;
using Reelay.Integrations.Metadata;
using Reelay.Integrations.Omdb;
using Reelay.Integrations.Options;
using Reelay.Integrations.Tmdb;

namespace Reelay.Integrations;

public static class DependencyInjection
{
    /// <summary>
    /// TMDB/OMDb metadata, Radarr/Sonarr/Jellyfin/Bazarr clients, the library importer and the health check.
    /// Binds the integration option sections and the Core sections it reads (App, Library, Import, Search,
    /// Downloader) — binding twice is harmless if the host binds them too.
    /// </summary>
    public static IServiceCollection AddReelayIntegrations(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<TmdbOptions>(configuration.GetSection(TmdbOptions.Section));
        services.Configure<OmdbOptions>(configuration.GetSection(OmdbOptions.Section));
        services.Configure<RadarrOptions>(configuration.GetSection(RadarrOptions.Section));
        services.Configure<SonarrOptions>(configuration.GetSection(SonarrOptions.Section));
        services.Configure<JellyfinOptions>(configuration.GetSection(JellyfinOptions.Section));
        services.Configure<BazarrOptions>(configuration.GetSection(BazarrOptions.Section));

        services.Configure<AppOptions>(configuration.GetSection(AppOptions.Section));
        services.Configure<LibraryOptions>(configuration.GetSection(LibraryOptions.Section));
        services.Configure<ImportOptions>(configuration.GetSection(ImportOptions.Section));
        services.Configure<SearchOptions>(configuration.GetSection(SearchOptions.Section));
        services.Configure<DownloaderOptions>(configuration.GetSection(DownloaderOptions.Section));

        services.AddMemoryCache();
        services.TryAddSingleton(TimeProvider.System);

        // Base addresses and keys are applied per request from IOptionsMonitor (settings can change at runtime).
        foreach (var name in new[]
                 {
                     IntegrationClients.Tmdb, IntegrationClients.Omdb, IntegrationClients.Radarr,
                     IntegrationClients.Sonarr, IntegrationClients.Jellyfin, IntegrationClients.Bazarr,
                 })
        {
            services.AddHttpClient(name, (sp, client) =>
                {
                    var app = sp.GetRequiredService<IOptionsMonitor<AppOptions>>().CurrentValue;
                    client.Timeout = TimeSpan.FromSeconds(name == IntegrationClients.Bazarr ? 300 : 60);
                    client.DefaultRequestHeaders.UserAgent.TryParseAdd($"{SafeProduct(app.Name)}/1.0");
                })
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AutomaticDecompression = DecompressionMethods.All,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                });
        }

        services.AddSingleton<ITmdbClient, TmdbClient>();
        services.AddSingleton<IOmdbClient, OmdbClient>();
        services.AddSingleton<IRadarrClient, RadarrClient>();
        services.AddSingleton<ISonarrClient, SonarrClient>();
        services.AddSingleton<IJellyfinClient, JellyfinClient>();
        services.AddSingleton<IBazarrClient, BazarrClient>();

        services.AddSingleton<IMetadataService>(sp => new MetadataService(
            sp.GetRequiredService<ITmdbClient>(),
            sp.GetRequiredService<IOmdbClient>(),
            sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(),
            sp.GetRequiredService<IOptionsMonitor<TmdbOptions>>(),
            sp.GetRequiredService<IOptionsMonitor<SearchOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<MetadataService>>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ILibraryImporter, LibraryImporter>();
        services.AddSingleton<IIntegrationHealth, IntegrationHealth>();

        return services;
    }

    private static string SafeProduct(string? name)
    {
        var safe = new string((name ?? "Reelay").Where(char.IsAsciiLetterOrDigit).ToArray());
        return safe.Length == 0 ? "Reelay" : safe;
    }
}
