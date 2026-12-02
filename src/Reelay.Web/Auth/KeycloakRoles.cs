using System.Buffers.Text;
using System.Text.Json;

namespace Reelay.Web.Auth;

/// <summary>Reads Keycloak role claims (<c>realm_access.roles</c>, <c>resource_access.&lt;client&gt;.roles</c>) from a JWT.</summary>
public static class KeycloakRoles
{
    /// <summary>Roles from the token's payload. The token is not validated here: it came from the token endpoint over TLS.</summary>
    public static IReadOnlySet<string> FromJwt(string? jwt, IEnumerable<string> clientIds)
    {
        var roles = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(jwt)) return roles;

        var parts = jwt.Split('.');
        if (parts.Length < 2) return roles; // opaque token

        try
        {
            var payload = Base64Url.DecodeFromChars(parts[1]);
            using var doc = JsonDocument.Parse(payload);
            Collect(doc.RootElement, clientIds, roles);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            // Not a JWT we can read: no roles.
        }
        return roles;
    }

    public static void Collect(JsonElement payload, IEnumerable<string> clientIds, ISet<string> roles)
    {
        if (payload.ValueKind != JsonValueKind.Object) return;

        if (payload.TryGetProperty("realm_access", out var realm))
            AddRoles(realm, roles);

        if (payload.TryGetProperty("resource_access", out var resources) && resources.ValueKind == JsonValueKind.Object)
        {
            foreach (var client in clientIds)
            {
                if (resources.TryGetProperty(client, out var clientAccess))
                    AddRoles(clientAccess, roles);
            }
        }

        // Flat "roles" claim (custom "User Client Role"/"User Realm Role" mapper with a plain claim name).
        if (payload.TryGetProperty("roles", out var flat))
            AddValues(flat, roles);
    }

    private static void AddRoles(JsonElement access, ISet<string> roles)
    {
        if (access.ValueKind == JsonValueKind.Object && access.TryGetProperty("roles", out var list))
            AddValues(list, roles);
    }

    private static void AddValues(JsonElement value, ISet<string> roles)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    roles.Add(item.GetString()!);
        }
        else if (value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
        {
            roles.Add(value.GetString()!);
        }
    }
}
