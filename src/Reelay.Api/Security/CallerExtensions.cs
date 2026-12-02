using System.Security.Claims;
using Reelay.Api.Options;
using Reelay.Core.Entities;

namespace Reelay.Api.Security;

public static class CallerExtensions
{
    /// <summary>preferred_username for Keycloak users, the key name for API keys.</summary>
    public static string? CallerName(this ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirst("name")?.Value ?? user.FindFirst("sub")?.Value;

    /// <summary>Web when the web front-end sent "X-Reelay-Client: web", else Api.</summary>
    public static RequestSource RequestSource(this HttpContext context, ApiOptions options) =>
        string.Equals(context.Request.Headers[options.ClientHeader].ToString(), "web", StringComparison.OrdinalIgnoreCase)
            ? Core.Entities.RequestSource.Web
            : Core.Entities.RequestSource.Api;
}
