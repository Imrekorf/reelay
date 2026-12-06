namespace Reelay.Extensions;

/// <summary>Configuration section <c>"Extensions"</c>: the extension host (sandbox) the API talks to.</summary>
public sealed class ExtensionsOptions
{
    public const string Section = "Extensions";

    /// <summary>Unix socket of the extension host. Empty = no extension host, so no providers.</summary>
    public string HostSocket { get; set; } = string.Empty;

    /// <summary>Unix socket the API serves the gateway on: the extension host's only way to the network.</summary>
    public string GatewaySocket { get; set; } = string.Empty;

    /// <summary>How often the provider list is fetched from the extension host (an unreachable host is retried every 5 s).</summary>
    public int RefreshSeconds { get; set; } = 30;

    /// <summary>Where installed extensions are unpacked, <c>{id}/{version}/</c>. Empty = <c>{App:DataDirectory}/extensions</c>.
    /// The extension host mounts it read-only.</summary>
    public string Directory { get; set; } = string.Empty;

    /// <summary>Use the extension host's sideloaded (unsigned) plugins from its plugin directory.</summary>
    public bool AllowSideloading { get; set; }

    /// <summary>How often the repositories are refreshed and auto-updates installed. 0 = never.</summary>
    public double UpdateCheckHours { get; set; } = 6;

    internal bool IsEnabled => !string.IsNullOrWhiteSpace(HostSocket);
}
