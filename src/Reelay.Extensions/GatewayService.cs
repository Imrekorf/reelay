using Grpc.Core;
using Microsoft.Extensions.Logging;
using Reelay.Core.Security;
using Reelay.Extensions.Protocol;
using Reelay.Providers.Abstractions;
using Reelay.Providers.Http;

namespace Reelay.Extensions;

/// <summary>
/// The extension host's way to the network: requests of a running provider call are checked (host allowlist, headers) and sent through the
/// API's <see cref="IHostLimitedHttp"/> (browser headers, impersonation, local network blocked), which holds every redirect hop to the
/// same allowlist.
/// </summary>
internal sealed class GatewayService(IHostLimitedHttp http, ActiveCalls calls, ILogger<GatewayService> logger) : Gateway.GatewayBase
{
    public override async Task<GatewayReply> Send(GatewayRequest request, ServerCallContext context)
    {
        if (calls.Get(request.CallId) is not { } call)
            return Refused("no provider call in progress with this id");
        if (request.ToProviderRequest() is not { } providerRequest)
            return Refused("not an http(s) URL, or an unreadable method");
        if (Problem(providerRequest, call) is { } problem)
        {
            logger.LogWarning("{Provider}: gateway request to {Host} refused: {Problem}", call.ProviderKey, providerRequest.Url.Host, problem);
            return Refused(problem);
        }

        var response = await http.SendAsync(providerRequest, call.Allows, context.CancellationToken).ConfigureAwait(false);
        return response.ToGatewayReply();
    }

    private static string? Problem(ProviderHttpRequest request, ActiveCalls.Call call) =>
        (call.Allows(request.Url.Host) ? null : $"{request.Url.Host} is not among the hosts the extension may reach")
        ?? HttpHeaderRules.Problem(request.Headers)
        ?? (HttpHeaderRules.IsToken(request.Destination) ? null : "invalid destination")
        ?? (request.ContentType is null || HttpHeaderRules.IsValidValue(request.ContentType) ? null : "invalid content type");

    private static GatewayReply Refused(string reason) => new() { Error = $"gateway refused the request: {reason}" };
}
