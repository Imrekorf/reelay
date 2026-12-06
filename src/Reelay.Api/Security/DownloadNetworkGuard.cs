using Reelay.Core.Services;
using Reelay.Providers.Http;

namespace Reelay.Api.Security;

/// <summary>Applies the providers' local-network rule (Http:AllowPrivateNetworks) to stream and subtitle hosts the engine fetches.</summary>
internal sealed class DownloadNetworkGuard(NetworkGuard guard) : IPublicNetworkGuard
{
    public Task<bool> IsPublicHostAsync(string host, CancellationToken cancellationToken) => guard.IsPublicHostAsync(host, cancellationToken);
}
