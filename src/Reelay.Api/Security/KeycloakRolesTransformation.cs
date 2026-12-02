using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Reelay.Api.Options;

namespace Reelay.Api.Security;

/// <summary>
/// Keycloak puts roles in <c>realm_access.roles</c> and <c>resource_access.&lt;client&gt;.roles</c> (JSON claims).
/// Adds them as <see cref="ClaimTypes.Role"/> claims so [Authorize(Roles/Policy)] works. Idempotent.
/// </summary>
public sealed class KeycloakRolesTransformation(IOptionsMonitor<AuthOptions> options) : IClaimsTransformation
{
    private const string MarkerClaim = "reelay:roles_mapped";

    public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        foreach (var identity in principal.Identities)
        {
            if (!identity.IsAuthenticated || identity.HasClaim(c => c.Type == MarkerClaim))
                continue;
            if (!identity.HasClaim(c => c.Type is "realm_access" or "resource_access"))
                continue;

            var existing = identity.FindAll(identity.RoleClaimType).Select(c => c.Value).ToHashSet(StringComparer.Ordinal);
            foreach (var role in ExtractRoles(identity.Claims, options.CurrentValue.ClientId))
            {
                if (existing.Add(role))
                    identity.AddClaim(new Claim(identity.RoleClaimType, role));
            }

            identity.AddClaim(new Claim(MarkerClaim, "1"));
        }

        return Task.FromResult(principal);
    }

    /// <summary>Realm roles plus the client roles of <paramref name="clientId"/> (all clients when null).</summary>
    public static IReadOnlyList<string> ExtractRoles(IEnumerable<Claim> claims, string? clientId)
    {
        var roles = new List<string>();
        foreach (var claim in claims)
        {
            if (claim.Type == "realm_access")
            {
                if (TryParse(claim.Value) is { } realm)
                    roles.AddRange(ReadRoles(realm));
            }
            else if (claim.Type == "resource_access")
            {
                if (TryParse(claim.Value) is not { ValueKind: JsonValueKind.Object } resources)
                    continue;
                foreach (var client in resources.EnumerateObject())
                {
                    if (string.IsNullOrEmpty(clientId) || string.Equals(client.Name, clientId, StringComparison.Ordinal))
                        roles.AddRange(ReadRoles(client.Value));
                }
            }
        }

        return roles.Distinct(StringComparer.Ordinal).ToList();
    }

    private static IEnumerable<string> ReadRoles(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("roles", out var roles) || roles.ValueKind != JsonValueKind.Array)
            yield break;
        foreach (var role in roles.EnumerateArray())
            if (role.ValueKind == JsonValueKind.String && role.GetString() is { Length: > 0 } name)
                yield return name;
    }

    private static JsonElement? TryParse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
