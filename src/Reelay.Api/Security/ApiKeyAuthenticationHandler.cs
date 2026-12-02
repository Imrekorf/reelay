using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reelay.Api.Options;
using Reelay.Core.Data;
using Reelay.Core.Entities;

namespace Reelay.Api.Security;

public sealed class ApiKeyAuthenticationOptions : AuthenticationSchemeOptions
{
    /// <summary>LastUsedAt is written at most this often per key.</summary>
    public TimeSpan LastUsedUpdateInterval { get; set; } = TimeSpan.FromMinutes(5);
}

/// <summary>Authenticates the SHA-256 hash of the API key header against the ApiKeys table.</summary>
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<ApiKeyAuthenticationOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptionsMonitor<AuthOptions> authOptions,
    ReelayDbContext db,
    TimeProvider time)
    : AuthenticationHandler<ApiKeyAuthenticationOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiKey";
    public const string ApiKeyIdClaim = "reelay:api_key_id";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var auth = authOptions.CurrentValue;
        var presented = Request.Headers[auth.ApiKeyHeader].ToString();
        if (string.IsNullOrWhiteSpace(presented))
            return AuthenticateResult.NoResult();

        var hash = ApiKeyHasher.Hash(presented);
        var key = await db.ApiKeys.AsNoTracking().FirstOrDefaultAsync(k => k.KeyHash == hash, Context.RequestAborted);
        if (key is null)
        {
            Logger.LogWarning("Rejected an unknown API key from {Ip}", Context.Connection.RemoteIpAddress);
            return AuthenticateResult.Fail("Invalid API key.");
        }

        await TouchLastUsedAsync(key);
        return AuthenticateResult.Success(CreateTicket(key, auth));
    }

    private async Task TouchLastUsedAsync(ApiKey key)
    {
        var now = time.GetUtcNow();
        if (key.LastUsedAt is { } last && now - last < Options.LastUsedUpdateInterval)
            return;
        try
        {
            await db.ApiKeys.Where(k => k.Id == key.Id).ExecuteUpdateAsync(s => s.SetProperty(k => k.LastUsedAt, now), Context.RequestAborted);
        }
        catch (DbUpdateException ex)
        {
            Logger.LogDebug(ex, "Could not update LastUsedAt of API key {Name}", key.Name);
        }
    }

    private AuthenticationTicket CreateTicket(ApiKey key, AuthOptions auth)
    {
        Claim[] identityClaims =
        [
            new(ClaimTypes.Name, key.Name),
            new(ClaimTypes.NameIdentifier, $"apikey:{key.Id}"),
            new(ApiKeyIdClaim, key.Id.ToString()),
        ];
        var roleClaims = ApiKeyRoles.ToRoleNames(key.Role, auth).Select(role => new Claim(ClaimTypes.Role, role));
        var identity = new ClaimsIdentity(identityClaims.Concat(roleClaims), SchemeName, ClaimTypes.Name, ClaimTypes.Role);
        return new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
    }
}
