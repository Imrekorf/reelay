using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Reelay.Client;

public static class ServiceCollectionExtensions
{
    /// <summary>Registers <see cref="ReelayApiClient"/> as a typed HttpClient.</summary>
    public static IHttpClientBuilder AddReelayClient(this IServiceCollection services, Action<ReelayClientOptions> configure)
    {
        services.AddOptions<ReelayClientOptions>().Configure(configure);

        var builder = services.AddHttpClient<ReelayApiClient>((sp, http) =>
        {
            var options = sp.GetRequiredService<IOptions<ReelayClientOptions>>().Value;
            if (string.IsNullOrWhiteSpace(options.BaseUrl))
                throw new InvalidOperationException("ReelayClientOptions.BaseUrl is not configured.");

            http.BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/");
            http.Timeout = options.Timeout;
            http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            if (!string.IsNullOrWhiteSpace(options.ClientName))
                http.DefaultRequestHeaders.TryAddWithoutValidation("X-Reelay-Client", options.ClientName);
            if (!string.IsNullOrWhiteSpace(options.ApiKey))
                http.DefaultRequestHeaders.TryAddWithoutValidation("X-Api-Key", options.ApiKey);
        });

        builder.AddHttpMessageHandler(sp =>
        {
            var factory = sp.GetRequiredService<IOptions<ReelayClientOptions>>().Value.MessageHandlerFactory;
            return factory is null ? new PassThroughHandler() : factory(sp);
        });

        return builder;
    }

    private sealed class PassThroughHandler : DelegatingHandler;
}
