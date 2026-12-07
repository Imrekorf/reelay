using Grpc.Core;
using Reelay.Extensions.Protocol;
using Reelay.Extensions.Streams;
using Reelay.Providers.Abstractions;

namespace Reelay.Extensions;

/// <summary>
/// A provider running in the extension host. Each call carries the provider's settings and is open for gateway
/// requests while it runs, to <paramref name="allowedHosts"/> plus the hosts of its URL settings (null = any public
/// host). An unreachable host answers Unreachable (availability: Unknown).
/// </summary>
public sealed class RemoteProvider(
    ProviderDescriptor descriptor, Protocol.ExtensionHost.ExtensionHostClient host, ActiveCalls calls, HostAllowlist? allowedHosts = null) : IMediaProvider
{
    public ProviderDescriptor Descriptor => descriptor;

    public Task<AvailabilityResult> CheckAvailabilityAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken) =>
        CallAsync(media, context,
            call => host.CheckAvailabilityAsync(call, cancellationToken: cancellationToken).ResponseAsync,
            reply => reply.ToResult(),
            AvailabilityResult.Unknown);

    /// <summary>Resolves in the extension host, then checks the streams here (<see cref="StreamCheck"/>).</summary>
    public async Task<ResolveResult> ResolveAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        var result = await CallAsync(media, context,
            call => host.ResolveAsync(call, cancellationToken: cancellationToken).ResponseAsync,
            reply => reply.ToResult(),
            detail => ResolveResult.Fail(ResolveOutcome.Unreachable, detail)).ConfigureAwait(false);
        return await StreamCheck.KeepWorkingAsync(result, context, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TResult> CallAsync<TReply, TResult>(
        MediaRef media, ProviderContext context, Func<ProviderCall, Task<TReply>> send, Func<TReply, TResult> toResult, Func<string, TResult> unreachable)
    {
        using var call = calls.Begin(descriptor.Key, allowedHosts?.WithUrlHostsOf(context.Settings.Values));
        try
        {
            return toResult(await send(CreateCall(call.Id, media, context)).ConfigureAwait(false));
        }
        catch (RpcException ex)
        {
            return unreachable($"extension host: {ex.StatusCode} {ex.Status.Detail}".TrimEnd());
        }
    }

    private ProviderCall CreateCall(string callId, MediaRef media, ProviderContext context)
    {
        var call = new ProviderCall
        {
            CallId = callId,
            ProviderKey = descriptor.Key,
            Media = media.ToInfo(),
            UserAgent = context.Http.UserAgent,
        };
        foreach (var (name, value) in context.Settings.Where(s => s.Value is not null))
            call.Settings[name] = value!;
        if (context.Http.ImpersonationTarget is { } target)
            call.ImpersonationTarget = target;
        return call;
    }
}
