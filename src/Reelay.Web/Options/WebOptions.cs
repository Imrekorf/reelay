namespace Reelay.Web.Options;

// Bound from config.ini (REELAY_CONFIG) + environment (Section__Key, REELAY_Section__Key).

public sealed class AppOptions
{
    public const string Section = "App";

    /// <summary>Shown in the header and page titles.</summary>
    public string Name { get; set; } = "Reelay";

    /// <summary>Default location of config.ini and the data protection keys.</summary>
    public string DataDirectory { get; set; } = "data";
}

public sealed class WebOptions
{
    public const string Section = "Web";

    /// <summary>Base URL of the Reelay API (required), e.g. http://reelay-api:8080.</summary>
    public string? ApiBaseUrl { get; set; }

    /// <summary>Directory for ASP.NET data protection keys. Default: &lt;App:DataDirectory&gt;/web-keys.</summary>
    public string? DataProtectionPath { get; set; }

    /// <summary>Optional path base when served under a sub path (e.g. /reelay).</summary>
    public string? PathBase { get; set; }

    /// <summary>Honour X-Forwarded-For/Proto/Host (reverse proxy).</summary>
    public bool UseForwardedHeaders { get; set; } = true;

    /// <summary>Comma separated proxy IPs to trust. Empty = trust any (container network behind nginx).</summary>
    public string? KnownProxies { get; set; }

    /// <summary>Dashboard poll interval while something is pending/active.</summary>
    public int ActivePollSeconds { get; set; } = 2;

    /// <summary>Dashboard poll interval when everything is idle.</summary>
    public int IdlePollSeconds { get; set; } = 20;
}

public sealed class OidcOptions
{
    public const string Section = "Oidc";

    /// <summary>Issuer URL, e.g. https://auth.example.com/realms/home (required).</summary>
    public string? Authority { get; set; }

    public string? ClientId { get; set; }

    /// <summary>Empty for a public client (PKCE only).</summary>
    public string? ClientSecret { get; set; }

    /// <summary>Extra scopes on top of "openid profile email" (space or comma separated).</summary>
    public string? Scopes { get; set; }

    public bool RequireHttpsMetadata { get; set; } = true;

    public string CallbackPath { get; set; } = "/signin-oidc";

    public string SignedOutCallbackPath { get; set; } = "/signout-callback-oidc";

    /// <summary>Additional Keycloak clients whose resource_access roles count (comma separated), besides ClientId.</summary>
    public string? RoleClients { get; set; }

    /// <summary>Refresh the access token this many seconds before it expires.</summary>
    public int RefreshBeforeExpirySeconds { get; set; } = 60;

    /// <summary>Cookie session lifetime (sliding), in hours. The refresh token still bounds the session.</summary>
    public int SessionHours { get; set; } = 12;

    public IEnumerable<string> ExtraScopes() =>
        (Scopes ?? "").Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public IEnumerable<string> RoleClientIds() =>
        new[] { ClientId }.Concat((RoleClients ?? "").Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!).Distinct();
}

public sealed class AuthRoleOptions
{
    public const string Section = "Auth";

    /// <summary>false = no sign-in (no Keycloak), every visitor is an administrator. Local development only; same key as the API's Auth:Enabled.</summary>
    public bool Enabled { get; set; } = true;

    public string AdminRole { get; set; } = "reelay-admin";

    /// <summary>Role needed to use the UI. Empty = any signed-in user.</summary>
    public string UserRole { get; set; } = "reelay-user";
}
