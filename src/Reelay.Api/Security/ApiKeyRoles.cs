using Reelay.Api.Options;

namespace Reelay.Api.Security;

/// <summary>Role stored with an API key; mapped to the configured role names at authentication time.</summary>
public static class ApiKeyRoles
{
    public const string User = "User";
    public const string Admin = "Admin";

    /// <summary>"User"/"Admin" or the configured role names → canonical name; null when unknown.</summary>
    public static string? Normalize(string? role, AuthOptions options) =>
        Matches(role, User, options.UserRole) ? User
        : Matches(role, Admin, options.AdminRole) ? Admin
        : null;

    /// <summary>Role claims for a key: admins also get the user role.</summary>
    public static IEnumerable<string> ToRoleNames(string storedRole, AuthOptions options) =>
        Normalize(storedRole, options) switch
        {
            Admin => [options.AdminRole, options.UserRole],
            User => [options.UserRole],
            _ => [],
        };

    private static bool Matches(string? role, params string[] names) =>
        names.Any(name => string.Equals(role?.Trim(), name, StringComparison.OrdinalIgnoreCase));
}
