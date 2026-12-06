using System.Net;
using System.Reflection;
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
    /// Registers <see cref="ProviderHttpOptions"/> (section <c>"Http"</c>), <see cref="NetworkGuard"/>,
    /// <see cref="IProviderHttp"/> and every concrete <see cref="IMediaProvider"/> in this assembly as singletons.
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

        foreach (var type in BuiltInProviderTypes())
            services.TryAddEnumerable(ServiceDescriptor.Singleton(typeof(IMediaProvider), type));

        return services;
    }

    /// <summary>Concrete, public <see cref="IMediaProvider"/> types in this assembly.</summary>
    public static IReadOnlyList<Type> BuiltInProviderTypes() =>
        typeof(ServiceCollectionExtensions).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false, IsPublic: true } && typeof(IMediaProvider).IsAssignableFrom(t))
            .Where(t => t.GetCustomAttribute<ExcludeFromRegistrationAttribute>() is null)
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();
}

/// <summary>Keeps an <see cref="IMediaProvider"/> class out of the automatic registration (e.g. work in progress).</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ExcludeFromRegistrationAttribute : Attribute;
