namespace Reelay.Client;

public sealed class ReelayClientOptions
{
    /// <summary>Base URL of the Reelay API, e.g. <c>http://reelay-api:8080/</c>.</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>Sent as <c>X-Reelay-Client</c> when set (the web UI uses "web").</summary>
    public string? ClientName { get; set; }

    /// <summary>Sent as <c>X-Api-Key</c> when set (automation tools).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Request timeout. Search/availability checks can take a while.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(100);

    /// <summary>
    /// Optional extra handler in the pipeline, e.g. one that attaches the signed-in user's bearer token.
    /// Called once per handler pipeline (handlers are pooled by IHttpClientFactory, so it must not capture
    /// per-user state directly).
    /// </summary>
    public Func<IServiceProvider, DelegatingHandler>? MessageHandlerFactory { get; set; }
}
