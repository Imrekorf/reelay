namespace Reelay.Extensions;

/// <summary>Configuration section <c>"Extensions"</c>: the extension host (sandbox) the API talks to.</summary>
public sealed class ExtensionsOptions
{
    public const string Section = "Extensions";

    /// <summary>Unix socket of the extension host. Empty = no extension host: only built-in providers.</summary>
    public string HostSocket { get; set; } = string.Empty;

    /// <summary>Unix socket the API serves the gateway on: the extension host's only way to the network.</summary>
    public string GatewaySocket { get; set; } = string.Empty;

    /// <summary>How often the provider list is fetched from the extension host (an unreachable host is retried every 5 s).</summary>
    public int RefreshSeconds { get; set; } = 30;

    internal bool IsEnabled => !string.IsNullOrWhiteSpace(HostSocket);
}
