using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Reelay.Api.Options;

namespace Reelay.Api.Security;

/// <summary>Auth:Enabled=false: everyone is "dev" with user and admin role.</summary>
public sealed class DevAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptionsMonitor<AuthOptions> authOptions)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var auth = authOptions.CurrentValue;
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, "dev"),
                new Claim(ClaimTypes.NameIdentifier, "dev"),
                new Claim(ClaimTypes.Role, auth.UserRole),
                new Claim(ClaimTypes.Role, auth.AdminRole),
            ],
            AuthSetup.DevScheme, ClaimTypes.Name, ClaimTypes.Role);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
