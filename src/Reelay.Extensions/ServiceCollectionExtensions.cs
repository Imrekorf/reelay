using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reelay.Extensions.Protocol;

namespace Reelay.Extensions;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// The extension host connection when <c>Extensions:HostSocket</c> is set: the gateway server, the connector
    /// that registers the host's providers, and <see cref="ActiveCalls"/>. Needs IProviderRegistry, IProviderScorer
    /// and IProviderHttp.
    /// </summary>
    public static IServiceCollection AddReelayExtensions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(ExtensionsOptions.Section);
        services.Configure<ExtensionsOptions>(section);
        var options = section.Get<ExtensionsOptions>() ?? new ExtensionsOptions();
        if (!options.IsEnabled)
            return services;
        if (string.IsNullOrWhiteSpace(options.GatewaySocket))
            throw new InvalidOperationException("Extensions:GatewaySocket must be set when Extensions:HostSocket is.");

        services.AddSingleton<ActiveCalls>();
        services.AddSingleton(_ => new Protocol.ExtensionHost.ExtensionHostClient(UnixSocketGrpc.CreateChannel(options.HostSocket)));
        services.AddHostedService<GatewayServer>();
        services.AddHostedService<ExtensionHostConnector>();
        return services;
    }
}
