namespace Reelay.ExtensionHost;

/// <summary>Configuration section <c>"ExtensionHost"</c> (environment: <c>ExtensionHost__Socket</c>…).</summary>
public sealed class ExtensionHostOptions
{
    public const string Section = "ExtensionHost";

    /// <summary>Unix socket this host serves the API on.</summary>
    public string Socket { get; set; } = string.Empty;

    /// <summary>Unix socket of the API's gateway: the only way providers reach the network.</summary>
    public string GatewaySocket { get; set; } = string.Empty;

    /// <summary>Sideloaded (unsigned) provider assemblies: one sub-folder or dll per plugin. Empty = none.</summary>
    public string? PluginDirectory { get; set; }

    /// <summary>Installed extensions, <c>{id}/{version}/</c>, written by the API; mount it read-only.</summary>
    public string? ExtensionsDirectory { get; set; }
}
