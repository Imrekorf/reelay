using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Reelay.Web.Options;

namespace Reelay.Web.Auth;

/// <summary>Local development only (Auth:Enabled=false): every visitor is a signed-in administrator.</summary>
public sealed class DevAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptionsMonitor<AuthRoleOptions> roles)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Development";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var current = roles.CurrentValue;
        var claims = new List<Claim>
        {
            new(Policies.NameClaimType, "dev"),
            new(ClaimTypes.NameIdentifier, "dev"),
        };
        claims.AddRange(new[] { current.AdminRole, current.UserRole }
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => new Claim(Policies.RoleClaimType, r)));
        var identity = new ClaimsIdentity(claims, SchemeName, Policies.NameClaimType, Policies.RoleClaimType);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
