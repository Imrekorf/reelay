using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Reelay.Api.Options;

namespace Reelay.Api.Security;

public static class Policies
{
    /// <summary>Auth:UserRole or Auth:AdminRole.</summary>
    public const string User = "User";

    /// <summary>Auth:AdminRole.</summary>
    public const string Admin = "Admin";
}

/// <summary>Keycloak JWT or API key (picked per request by the API key header). Auth:* is read once at startup.</summary>
public static class AuthSetup
{
    public const string SelectorScheme = "Reelay";
    public const string DevScheme = "Development";

    public static IServiceCollection AddReelayAuth(this IServiceCollection services, IConfiguration configuration)
    {
        var auth = configuration.GetSection(AuthOptions.Section).Get<AuthOptions>() ?? new AuthOptions();
        services.AddTransient<IClaimsTransformation, KeycloakRolesTransformation>();

        if (auth.Enabled)
            services.AddJwtOrApiKeyAuthentication(auth);
        else
            services.AddAuthentication(DevScheme).AddScheme<AuthenticationSchemeOptions, DevAuthenticationHandler>(DevScheme, null);

        services.AddRolePolicies(auth);
        return services;
    }

    public static void LogAuthState(this WebApplication app)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Reelay.Auth");
        if (AuthWarning(app.Services.GetRequiredService<IOptions<AuthOptions>>().Value) is { } warning)
            logger.LogWarning("{Warning}", warning);
    }

    private static void AddJwtOrApiKeyAuthentication(this IServiceCollection services, AuthOptions auth) =>
        services.AddAuthentication(SelectorScheme)
            .AddPolicyScheme(SelectorScheme, "JWT or API key", o => o.ForwardDefaultSelector = context =>
                context.Request.Headers.ContainsKey(auth.ApiKeyHeader)
                    ? ApiKeyAuthenticationHandler.SchemeName
                    : JwtBearerDefaults.AuthenticationScheme)
            .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, null)
            .AddJwtBearer(o => ConfigureKeycloak(o, auth));

    private static void ConfigureKeycloak(JwtBearerOptions options, AuthOptions auth)
    {
        var hasAudience = !string.IsNullOrWhiteSpace(auth.Audience);
        options.Authority = string.IsNullOrWhiteSpace(auth.Authority) ? null : auth.Authority.TrimEnd('/');
        options.Audience = hasAudience ? auth.Audience : null;
        options.RequireHttpsMetadata = auth.RequireHttpsMetadata;
        options.MapInboundClaims = false;
        options.TokenValidationParameters.NameClaimType = "preferred_username";
        options.TokenValidationParameters.RoleClaimType = ClaimTypes.Role;
        options.TokenValidationParameters.ValidateAudience = hasAudience;
    }

    /// <summary>Endpoints without an explicit policy require the user role.</summary>
    private static void AddRolePolicies(this IServiceCollection services, AuthOptions auth)
    {
        var user = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireRole(auth.UserRole, auth.AdminRole).Build();
        services.AddAuthorizationBuilder()
            .AddPolicy(Policies.User, user)
            .AddPolicy(Policies.Admin, p => p.RequireAuthenticatedUser().RequireRole(auth.AdminRole))
            .SetFallbackPolicy(user);
    }

    private static string? AuthWarning(AuthOptions auth) => auth switch
    {
        { Enabled: false } => "!!! AUTHENTICATION IS DISABLED (Auth:Enabled=false): every caller is an administrator. Local development only !!!",
        { Authority: null or "" } => "Auth:Authority is not set: Keycloak tokens cannot be validated, only API keys work",
        { Audience: null or "" } => "Auth:Audience is not set: the token audience is not checked",
        _ => null,
    };
}
