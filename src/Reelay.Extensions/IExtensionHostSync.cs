namespace Reelay.Extensions;

/// <summary>Whether the extension host loaded an installed extension version, and why not.</summary>
public sealed record ExtensionLoadState(string Id, string Version, string? Error);

/// <summary>Hands the installed extensions to the extension host.</summary>
public interface IExtensionHostSync
{
    bool IsConfigured { get; }

    /// <summary>As of the last sync; empty before the first one.</summary>
    IReadOnlyList<ExtensionLoadState> Extensions { get; }

    /// <summary>Sends the installed extensions and registers the providers; false when the host is unreachable.</summary>
    Task<bool> SyncAsync(CancellationToken cancellationToken);
}

/// <summary>No extension host configured (<c>Extensions:HostSocket</c> empty).</summary>
internal sealed class NoExtensionHost : IExtensionHostSync
{
    public bool IsConfigured => false;

    public IReadOnlyList<ExtensionLoadState> Extensions => [];

    public Task<bool> SyncAsync(CancellationToken cancellationToken) => Task.FromResult(false);
}
