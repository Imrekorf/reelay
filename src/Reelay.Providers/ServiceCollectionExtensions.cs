using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Reelay.Providers.Abstractions;
using Reelay.Providers.Http;

namespace Reelay.Providers;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the HTTP layer providers run on: <see cref="ProviderHttpOptions"/> (section <c>"Http"</c>),
    /// <see cref="NetworkGuard"/>, <see cref="IProviderHttp"/> and <see cref="IHostLimitedHttp"/>, as singletons.
    /// The providers themselves come from extensions.
    /// </summary>
    public static IServiceCollection AddReelayProviders(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ProviderHttpOptions>().Bind(configuration.GetSection(ProviderHttpOptions.SectionName));
        services.TryAddSingleton<NetworkGuard>();

        services.AddHttpClient(ProviderHttp.HttpClientName, client =>
            {
                // Per-request timeouts are applied by ProviderHttp.
                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            .ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
            {
                ConnectCallback = sp.GetRequiredService<NetworkGuard>().ConnectAsync,
                AutomaticDecompression = DecompressionMethods.All,
                UseCookies = false, // cookies are kept per host by ProviderHttp
                AllowAutoRedirect = false, // ProviderHttp follows redirects itself, checking each hop
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = TimeSpan.FromSeconds(10),
                EnableMultipleHttp2Connections = true,
            })
            // The handler is long-lived (PooledConnectionLifetime handles DNS changes).
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

        services.TryAddSingleton<ProviderHttp>();
        services.TryAddSingleton<IProviderHttp>(sp => sp.GetRequiredService<ProviderHttp>());
        services.TryAddSingleton<IHostLimitedHttp>(sp => sp.GetRequiredService<ProviderHttp>());
        return services;
    }
}
