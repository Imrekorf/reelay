using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Reelay.Api.Options;
using Scalar.AspNetCore;

namespace Reelay.Api.Hosting;

public static class OpenApiSetup
{
    public static IServiceCollection AddReelayOpenApi(this IServiceCollection services, IConfiguration configuration)
    {
        var apiKeyHeader = configuration.GetSection(AuthOptions.Section).Get<AuthOptions>()?.ApiKeyHeader ?? new AuthOptions().ApiKeyHeader;
        services.AddOpenApi(o => o.AddDocumentTransformer(new SecuritySchemesTransformer(apiKeyHeader)));
        return services;
    }

    /// <summary>/openapi/v1.json and the Scalar UI, when Api:EnableDocs (default: Development only).</summary>
    public static void MapReelayDocs(this WebApplication app)
    {
        if (!(HttpSetup.ApiOptionsFrom(app.Configuration).EnableDocs ?? app.Environment.IsDevelopment()))
            return;
        app.MapOpenApi().AllowAnonymous();
        app.MapScalarApiReference(o => o.WithTitle("Reelay API")).AllowAnonymous();
    }

    private sealed class SecuritySchemesTransformer(string apiKeyHeader) : IOpenApiDocumentTransformer
    {
        public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
        {
            document.Info.Title = "Reelay API";
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
            document.Components.SecuritySchemes["Bearer"] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT",
                Description = "Keycloak access token",
            };
            document.Components.SecuritySchemes["ApiKey"] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey,
                In = ParameterLocation.Header,
                Name = apiKeyHeader,
            };
            document.Security =
            [
                new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("ApiKey", document)] = [] },
                new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("Bearer", document)] = [] },
            ];
            return Task.CompletedTask;
        }
    }
}
