using Grpc.Core;
using Reelay.Extensions.Protocol;
using Reelay.Providers.Abstractions;

namespace Reelay.ExtensionHost;

/// <summary><see cref="IProviderHttp"/> for one provider call: every request goes to the API's gateway.</summary>
internal sealed class GatewayHttp(Gateway.GatewayClient gateway, string callId, string userAgent, string? impersonationTarget) : IProviderHttp
{
    public string UserAgent => userAgent;

    public string? ImpersonationTarget => impersonationTarget;

    public async Task<ProviderHttpResponse> SendAsync(ProviderHttpRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var reply = await gateway.SendAsync(request.ToGatewayRequest(callId), cancellationToken: cancellationToken);
            return reply.ToProviderResponse();
        }
        catch (RpcException ex)
        {
            return new ProviderHttpResponse { Error = $"gateway: {ex.Status.Detail}", FinalUrl = request.Url };
        }
    }
}
