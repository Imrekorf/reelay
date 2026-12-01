using Microsoft.Extensions.Logging;

namespace Reelay.Providers.Abstractions;

/// <summary>
/// A streaming source. One implementation per provider; built-ins live in Reelay.Providers, extensions
/// are assemblies in the plugin directory. Implementations must be stateless and thread-safe (one
/// instance serves all jobs) and must not throw for expected failures: return a <see cref="ResolveResult"/>.
/// </summary>
public interface IMediaProvider
{
    ProviderDescriptor Descriptor { get; }

    /// <summary>
    /// Cheap check (one request, no decryption) whether the provider has the media. Used for the
    /// "N sources" count in search. Return <see cref="Availability.Unknown"/> if it can't be told cheaply.
    /// </summary>
    Task<AvailabilityResult> CheckAvailabilityAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken);

    /// <summary>Find playable streams, best first.</summary>
    Task<ResolveResult> ResolveAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken);
}

/// <summary>Everything a provider gets from the host for one call.</summary>
public sealed class ProviderContext
{
    public required IReadOnlyDictionary<string, string?> Settings { get; init; }
    public required IProviderHttp Http { get; init; }
    public required ILogger Logger { get; init; }

    public string? Get(string name) => Settings.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    public string Require(string name) =>
        Get(name) ?? throw new InvalidOperationException($"Provider setting '{name}' is not set.");

    /// <summary>The provider's "BaseUrl" setting without trailing slash.</summary>
    public string BaseUrl => Require("BaseUrl").TrimEnd('/');
}
