namespace Reelay.Api.Options;

// Options owned by the API host. Like the Core options they are discovered by the settings catalog
// (public const Section), but all of them are bootstrap-only: read at startup, never from the database.

public sealed class DatabaseOptions
{
    public const string Section = "Database";

    /// <summary>SQLite connection string. Empty = "Data Source=&lt;App:DataDirectory&gt;/reelay.db".</summary>
    public string? ConnectionString { get; set; }
}

public sealed class SecurityOptions
{
    public const string Section = "Security";

    /// <summary>Base64 encoded 32-byte key for secrets at rest (prefer an environment variable). Empty = key file.</summary>
    public string? EncryptionKey { get; set; }

    /// <summary>Key file used when EncryptionKey is empty; generated on first start. Empty = &lt;App:DataDirectory&gt;/reelay.key.</summary>
    public string? KeyFile { get; set; }
}

public sealed class AuthOptions
{
    public const string Section = "Auth";

    /// <summary>false = no authentication, every caller is an admin. Local development only.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Keycloak realm URL, e.g. https://auth.example.com/realms/homelab.</summary>
    public string? Authority { get; set; }

    /// <summary>Expected "aud" of access tokens (add an audience mapper in Keycloak). Empty = audience not checked.</summary>
    public string? Audience { get; set; }

    /// <summary>Keycloak client whose client roles (resource_access.&lt;ClientId&gt;.roles) are mapped as well.</summary>
    public string? ClientId { get; set; } = "reelay";

    public bool RequireHttpsMetadata { get; set; } = true;

    /// <summary>Role for search, requests and the provider list.</summary>
    public string UserRole { get; set; } = "reelay-user";

    /// <summary>Role for settings, provider changes, API keys, deleting requests.</summary>
    public string AdminRole { get; set; } = "reelay-admin";

    /// <summary>Header that carries an API key.</summary>
    public string ApiKeyHeader { get; set; } = "X-Api-Key";
}

public sealed class ApiOptions
{
    public const string Section = "Api";

    /// <summary>Serve /openapi/v1.json and the Scalar UI (/scalar). Empty = only in Development.</summary>
    public bool? EnableDocs { get; set; }

    /// <summary>Origins allowed by CORS (comma separated in env/ini lists). Empty = CORS off.</summary>
    public List<string> CorsOrigins { get; set; } = [];

    /// <summary>Honour X-Forwarded-For/Proto/Host (behind nginx).</summary>
    public bool ForwardedHeaders { get; set; } = true;

    /// <summary>Proxies whose forwarded headers are trusted. Empty = trust any (the API is not exposed directly).</summary>
    public List<string> KnownProxies { get; set; } = [];

    /// <summary>Header the web front-end sends ("X-Reelay-Client: web") so requests are recorded with source Web.</summary>
    public string ClientHeader { get; set; } = "X-Reelay-Client";
}
