using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Reelay.Web.Options;

namespace Reelay.Web.Auth;

public static class AuthSetup
{
    public static IServiceCollection AddReelayAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        var oidc = configuration.GetSection(OidcOptions.Section).Get<OidcOptions>() ?? new OidcOptions();
        var roles = configuration.GetSection(AuthRoleOptions.Section).Get<AuthRoleOptions>() ?? new AuthRoleOptions();

        services.AddSingleton<OidcTokenRefresher>();
        services.AddSingleton<CircuitServicesAccessor>();
        services.AddScoped<TokenStore>();
        services.AddScoped<CircuitHandler, ReelayCircuitHandler>();
        services.AddTransient<AccessTokenHandler>();

        if (!roles.Enabled)
        {
            // Local development: no Keycloak; pair with Auth:Enabled=false on the API (it then ignores tokens).
            services.AddAuthentication(DevAuthenticationHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, DevAuthenticationHandler>(DevAuthenticationHandler.SchemeName, null);
            services.AddAuthorizationBuilder()
                .SetDefaultPolicy(UserPolicy(roles))
                .SetFallbackPolicy(UserPolicy(roles))
                .AddPolicy(Policies.Admin, p => p.RequireAuthenticatedUser().RequireRole(roles.AdminRole));
            services.AddCascadingAuthenticationState();
            return services;
        }

        Validate(oidc);

        services.AddAuthentication(o =>
            {
                o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                o.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
            })
            .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, o => ConfigureCookie(o, oidc))
            .AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, o => ConfigureOpenIdConnect(o, oidc));

        services.AddAuthorizationBuilder()
            .SetDefaultPolicy(UserPolicy(roles))
            .SetFallbackPolicy(UserPolicy(roles))
            .AddPolicy(Policies.Admin, p => p.RequireAuthenticatedUser().RequireRole(roles.AdminRole));

        services.AddCascadingAuthenticationState();
        return services;
    }

    private static void Validate(OidcOptions oidc)
    {
        if (string.IsNullOrWhiteSpace(oidc.Authority) || string.IsNullOrWhiteSpace(oidc.ClientId))
            throw new InvalidOperationException(
                "Oidc:Authority and Oidc:ClientId must be configured (config.ini [Oidc] or env Oidc__Authority / Oidc__ClientId).");

        if (oidc.RequireHttpsMetadata && !oidc.Authority.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Oidc:Authority '{oidc.Authority}' is not HTTPS. Use HTTPS or set Oidc:RequireHttpsMetadata=false (development only).");
    }

    private static void ConfigureCookie(CookieAuthenticationOptions o, OidcOptions oidc)
    {
        o.Cookie.Name = "reelay.auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        o.ExpireTimeSpan = TimeSpan.FromHours(Math.Max(1, oidc.SessionHours));
        o.SlidingExpiration = true;
        o.AccessDeniedPath = "/account/access-denied";
        o.Events.OnValidatePrincipal = RefreshCookieTokensAsync;
    }

    private static void ConfigureOpenIdConnect(OpenIdConnectOptions o, OidcOptions oidc)
    {
        o.Authority = oidc.Authority;
        o.ClientId = oidc.ClientId;
        o.ClientSecret = string.IsNullOrWhiteSpace(oidc.ClientSecret) ? null : oidc.ClientSecret;
        o.RequireHttpsMetadata = oidc.RequireHttpsMetadata;
        o.ResponseType = OpenIdConnectResponseType.Code;
        o.UsePkce = true;
        o.SaveTokens = true;
        o.GetClaimsFromUserInfoEndpoint = false;
        o.MapInboundClaims = false;
        o.CallbackPath = oidc.CallbackPath;
        o.SignedOutCallbackPath = oidc.SignedOutCallbackPath;
        o.SignedOutRedirectUri = "/account/logged-out";

        o.Scope.Clear();
        foreach (var scope in new[] { "openid", "profile", "email" }.Concat(oidc.ExtraScopes()).Distinct())
            o.Scope.Add(scope);

        o.TokenValidationParameters.NameClaimType = Policies.NameClaimType;
        o.TokenValidationParameters.RoleClaimType = Policies.RoleClaimType;

        var roleClients = oidc.RoleClientIds().ToArray();
        o.Events.OnTokenValidated = context => AddKeycloakRoles(context, roleClients);
        // Keycloak needs client_id (or id_token_hint) to honour post_logout_redirect_uri without a confirmation page.
        o.Events.OnRedirectToIdentityProviderForSignOut = context =>
        {
            context.ProtocolMessage.ClientId = context.Options.ClientId;
            return Task.CompletedTask;
        };
        o.Events.OnRemoteFailure = context =>
        {
            var message = Uri.EscapeDataString(context.Failure?.Message ?? "Sign-in failed");
            context.Response.Redirect($"{context.Request.PathBase}/account/error?message={message}");
            context.HandleResponse();
            return Task.CompletedTask;
        };
    }

    /// <summary>Copies the realm/client roles from the tokens into role claims and drops the raw JSON containers.</summary>
    private static Task AddKeycloakRoles(TokenValidatedContext context, string[] roleClients)
    {
        if (context.Principal?.Identity is not ClaimsIdentity identity)
            return Task.CompletedTask;

        var found = new HashSet<string>(KeycloakRoles.FromJwt(context.TokenEndpointResponse?.AccessToken, roleClients));
        found.UnionWith(KeycloakRoles.FromJwt(context.TokenEndpointResponse?.IdToken, roleClients));
        foreach (var role in found.Where(r => !identity.HasClaim(Policies.RoleClaimType, r)))
            identity.AddClaim(new Claim(Policies.RoleClaimType, role));

        // Keep the cookie small.
        foreach (var claim in identity.FindAll(c => c.Type is "realm_access" or "resource_access").ToList())
            identity.RemoveClaim(claim);
        return Task.CompletedTask;
    }

    private static AuthorizationPolicy UserPolicy(AuthRoleOptions roles)
    {
        var builder = new AuthorizationPolicyBuilder().RequireAuthenticatedUser();
        if (!string.IsNullOrWhiteSpace(roles.UserRole))
            builder.RequireRole(roles.UserRole, roles.AdminRole);
        return builder.Build();
    }

    /// <summary>Refresh the saved access token shortly before it expires, on any normal HTTP request.</summary>
    private static async Task RefreshCookieTokensAsync(CookieValidatePrincipalContext context)
    {
        var tokens = TokenSet.FromProperties(context.Properties);
        if (tokens is null) return;

        var oidc = context.HttpContext.RequestServices
            .GetRequiredService<IOptions<OidcOptions>>().Value;
        if (!tokens.ExpiresWithin(TimeSpan.FromSeconds(Math.Max(5, oidc.RefreshBeforeExpirySeconds)))) return;

        var refresher = context.HttpContext.RequestServices.GetRequiredService<OidcTokenRefresher>();
        var refreshed = await refresher.RefreshAsync(tokens, context.HttpContext.RequestAborted);
        if (refreshed is null)
        {
            // Session at the IdP is gone: drop the cookie; the next protected request challenges again (SSO may make it silent).
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return;
        }

        refreshed.StoreIn(context.Properties);
        context.ShouldRenew = true;
    }
}
