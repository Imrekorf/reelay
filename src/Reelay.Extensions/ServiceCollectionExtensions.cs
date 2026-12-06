using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reelay.Extensions.Installing;
using Reelay.Extensions.Protocol;
using Reelay.Extensions.Repositories;
using Reelay.Providers.Http;

namespace Reelay.Extensions;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Extension repositories, the installer and the catalog; with <c>Extensions:HostSocket</c> set also the gateway
    /// server and the connector that hands installed extensions to the extension host and registers its providers.
    /// Needs the database, IProviderRegistry, IProviderScorer, IHostLimitedHttp, NetworkGuard and ISecretProtector.
    /// </summary>
    /// <param name="defaultDirectory">Extensions directory when <c>Extensions:Directory</c> is empty.</param>
    public static IServiceCollection AddReelayExtensions(this IServiceCollection services, IConfiguration configuration, string defaultDirectory)
    {
        var section = configuration.GetSection(ExtensionsOptions.Section);
        services.Configure<ExtensionsOptions>(section);
        var options = section.Get<ExtensionsOptions>() ?? new ExtensionsOptions();

        services.AddSingleton(new ExtensionFolders(string.IsNullOrWhiteSpace(options.Directory) ? defaultDirectory : options.Directory));
        services.AddSingleton<InstalledExtensions>();
        services.AddSingleton<ExtensionLock>();
        services.AddSingleton<ActiveCalls>();
        services.AddSingleton<RepositoryClient>();
        services.AddSingleton<RepositoryAccess>();
        services.AddScoped<ExtensionRepositoryService>();
        services.AddScoped<ExtensionInstaller>();
        services.AddScoped<ExtensionCatalog>();
        services.AddScoped<ExtensionUpdater>();
        services.AddHostedService<ExtensionUpdateService>();
        services.AddHttpClient(RepositoryClient.HttpClientName, client =>
            {
                client.Timeout = TimeSpan.FromMinutes(2);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Reelay");
            })
            .ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
            {
                ConnectCallback = sp.GetRequiredService<NetworkGuard>().ConnectAsync,
                AutomaticDecompression = System.Net.DecompressionMethods.All,
            });

        if (!options.IsEnabled)
        {
            services.AddSingleton<IExtensionHostSync, NoExtensionHost>();
            return services;
        }
        if (string.IsNullOrWhiteSpace(options.GatewaySocket))
            throw new InvalidOperationException("Extensions:GatewaySocket must be set when Extensions:HostSocket is.");

        services.AddSingleton(_ => new Protocol.ExtensionHost.ExtensionHostClient(UnixSocketGrpc.CreateChannel(options.HostSocket)));
        services.AddSingleton<ExtensionHostConnector>();
        services.AddSingleton<IExtensionHostSync>(sp => sp.GetRequiredService<ExtensionHostConnector>());
        services.AddHostedService(sp => sp.GetRequiredService<ExtensionHostConnector>());
        services.AddHostedService<GatewayServer>();
        return services;
    }
}
