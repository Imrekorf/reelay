using Reelay.Providers.Abstractions;

namespace Reelay.Providers.Http;

/// <summary><see cref="IProviderHttp"/> that can keep a request, redirects included, to the hosts a caller allows.</summary>
public interface IHostLimitedHttp : IProviderHttp
{
    /// <summary>Sends the request; a redirect to a host <paramref name="allowsHost"/> refuses ends it with an error.</summary>
    Task<ProviderHttpResponse> SendAsync(ProviderHttpRequest request, Func<string, bool> allowsHost, CancellationToken cancellationToken);
}
