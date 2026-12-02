using System.Net.Http.Headers;

namespace Reelay.Web.Auth;

/// <summary>
/// Attaches the current user's access token to API calls. IHttpClientFactory creates handlers in their own DI
/// scope, so the circuit's <see cref="TokenStore"/> is reached through <see cref="CircuitServicesAccessor"/>;
/// outside a circuit (plain HTTP request) the request's services are used.
/// </summary>
public sealed class AccessTokenHandler(CircuitServicesAccessor circuitAccessor, IHttpContextAccessor httpContextAccessor)
    : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var services = circuitAccessor.Services ?? httpContextAccessor.HttpContext?.RequestServices;
        var store = services?.GetService<TokenStore>();
        if (store is not null && request.Headers.Authorization is null)
        {
            var token = await store.GetAccessTokenAsync(cancellationToken);
            if (!string.IsNullOrEmpty(token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await base.SendAsync(request, cancellationToken);
    }
}
