using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using Reelay.Web.Options;

namespace Reelay.Web.Auth;

public static class AccountEndpoints
{
    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/account");

        group.MapGet("/login", (string? returnUrl, HttpContext context) =>
            {
                var target = LocalUrl(context, returnUrl);
                // Auth:Enabled=false (local development): nothing to sign in to.
                if (!context.RequestServices.GetRequiredService<IOptions<AuthRoleOptions>>().Value.Enabled)
                    return Results.Redirect(target);
                return TypedResults.Challenge(
                    new AuthenticationProperties { RedirectUri = target },
                    [OpenIdConnectDefaults.AuthenticationScheme]);
            })
            .AllowAnonymous();

        // POST only (a GET could be triggered by any page). Cross-site posts are rejected via Sec-Fetch-Site / Origin.
        group.MapPost("/logout", (HttpContext context) =>
            {
                if (IsCrossSite(context.Request)) return Results.BadRequest();
                if (!context.RequestServices.GetRequiredService<IOptions<AuthRoleOptions>>().Value.Enabled)
                    return Results.Redirect($"{context.Request.PathBase}/");

                return TypedResults.SignOut(
                    new AuthenticationProperties { RedirectUri = $"{context.Request.PathBase}/account/logged-out" },
                    [CookieAuthenticationDefaults.AuthenticationScheme, OpenIdConnectDefaults.AuthenticationScheme]);
            })
            .AllowAnonymous()
            .DisableAntiforgery();

        return endpoints;
    }

    private static string LocalUrl(HttpContext context, string? returnUrl)
    {
        var pathBase = context.Request.PathBase.Value ?? "";
        if (string.IsNullOrWhiteSpace(returnUrl)) return pathBase + "/";

        // Only same-site relative paths ("/x" or "x"); never "//host" or "/\host" or absolute URLs.
        var trimmed = returnUrl.Trim();
        if (trimmed.StartsWith("//") || trimmed.StartsWith("/\\") || trimmed.Contains("://") || trimmed.StartsWith('\\'))
            return pathBase + "/";
        if (!trimmed.StartsWith('/')) trimmed = "/" + trimmed;
        return pathBase + trimmed;
    }

    private static bool IsCrossSite(HttpRequest request)
    {
        var site = request.Headers["Sec-Fetch-Site"].ToString();
        if (site is "cross-site") return true;

        var origin = request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin) || origin == "null") return false;
        return !Uri.TryCreate(origin, UriKind.Absolute, out var o)
               || !string.Equals(o.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }
}
