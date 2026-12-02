using System.Net;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Formatters;
using Reelay.Api.Infrastructure;
using Reelay.Api.Options;
using Reelay.Api.Services;

namespace Reelay.Api.Hosting;

/// <summary>Controllers, error responses, CORS, forwarded headers and the request pipeline.</summary>
public static class HttpSetup
{
    public static IServiceCollection AddReelayHttp(this IServiceCollection services, IConfiguration configuration)
    {
        var api = ApiOptionsFrom(configuration);

        services.AddControllers(UseJsonOnly).AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        services.AddProblemDetails();
        services.AddExceptionHandler<ProblemExceptionHandler>();
        services.AddScoped<SettingsService>();
        services.AddScoped<ApiKeyService>();
        services.AddScoped<MediaDetailsService>();

        if (api.CorsOrigins.Count > 0)
            services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins([.. api.CorsOrigins]).AllowAnyHeader().AllowAnyMethod()));

        services.Configure<ForwardedHeadersOptions>(o => TrustProxies(o, api.KnownProxies));
        return services;
    }

    public static WebApplication UseReelayHttp(this WebApplication app)
    {
        var api = ApiOptionsFrom(app.Configuration);
        if (api.ForwardedHeaders)
            app.UseForwardedHeaders();

        app.UseExceptionHandler();
        app.UseStatusCodePages();
        if (api.CorsOrigins.Count > 0)
            app.UseCors();

        app.UseAuthentication();
        app.UseAuthorization();

        app.MapControllers();
        app.MapHealthChecks("/health").AllowAnonymous();
        app.MapReelayDocs();
        return app;
    }

    /// <summary>Api:* is bootstrap-only, so it is read once instead of through IOptionsMonitor.</summary>
    internal static ApiOptions ApiOptionsFrom(IConfiguration configuration) =>
        configuration.GetSection(ApiOptions.Section).Get<ApiOptions>() ?? new ApiOptions();

    private static void TrustProxies(ForwardedHeadersOptions options, IEnumerable<string> knownProxies)
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
        // Without configured proxies any sender is trusted: the API is only reachable through the reverse proxy.
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        foreach (var proxy in knownProxies)
            if (IPAddress.TryParse(proxy, out var address))
                options.KnownProxies.Add(address);
    }

    /// <summary>application/json only (no endpoint returns plain strings); keeps the OpenAPI responses to one media type.</summary>
    private static void UseJsonOnly(MvcOptions options)
    {
        options.OutputFormatters.RemoveType<StringOutputFormatter>();
        foreach (var json in options.OutputFormatters.OfType<SystemTextJsonOutputFormatter>())
            json.SupportedMediaTypes.Remove("text/json");
    }
}
