using Grpc.Core;
using Reelay.Extensions.Protocol;
using Reelay.Providers.Abstractions;
using ExtensionHostContract = Reelay.Extensions.Protocol.ExtensionHost;

namespace Reelay.ExtensionHost;

/// <summary>
/// Runs provider calls for the API. Provider failures and exceptions are answered as results, as the API's
/// resolver would report them; only cancellation ends a call with an RPC error.
/// </summary>
internal sealed class ExtensionHostService(LoadedProviders providers, Gateway.GatewayClient gateway, ILoggerFactory loggerFactory)
    : ExtensionHostContract.ExtensionHostBase
{
    private readonly ILogger _logger = loggerFactory.CreateLogger<ExtensionHostService>();

    public override Task<ListProvidersReply> ListProviders(ListProvidersRequest request, ServerCallContext context) =>
        Task.FromResult(CurrentProviders());

    public override Task<ListProvidersReply> SetExtensions(SetExtensionsRequest request, ServerCallContext context)
    {
        providers.SetExtensions(request.Extensions);
        return Task.FromResult(CurrentProviders());
    }

    private ListProvidersReply CurrentProviders() => new() { Providers = { providers.All }, Extensions = { providers.Extensions } };

    public override Task<AvailabilityReply> CheckAvailability(ProviderCall call, ServerCallContext context) =>
        RunAsync(call, context,
            (provider, media, providerContext, ct) => provider.CheckAvailabilityAsync(media, providerContext, ct),
            result => result.ToReply(),
            detail => AvailabilityResult.Unknown(detail).ToReply());

    public override Task<ResolveReply> Resolve(ProviderCall call, ServerCallContext context) =>
        RunAsync(call, context,
            (provider, media, providerContext, ct) => provider.ResolveAsync(media, providerContext, ct),
            result => result.ToReply(),
            detail => ResolveResult.Fail(ResolveOutcome.Error, detail).ToReply());

    private async Task<TReply> RunAsync<TResult, TReply>(
        ProviderCall call,
        ServerCallContext context,
        Func<IMediaProvider, MediaRef, ProviderContext, CancellationToken, Task<TResult>> invoke,
        Func<TResult, TReply> toReply,
        Func<string, TReply> failure)
    {
        if (providers.Get(call.ProviderKey) is not { } provider)
            return failure($"unknown provider '{call.ProviderKey}'");

        var media = (call.Media ?? new MediaInfo()).ToMediaRef();
        try
        {
            var result = await invoke(provider, media, CreateContext(call), context.CancellationToken);
            return result is null ? failure("provider returned null") : toReply(result);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Provider {Key} threw for {Media}", call.ProviderKey, media);
            return failure($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private ProviderContext CreateContext(ProviderCall call) => new()
    {
        Settings = call.Settings.ToDictionary(s => s.Key, s => (string?)s.Value, StringComparer.OrdinalIgnoreCase),
        Http = new GatewayHttp(gateway, call.CallId, call.UserAgent, call.HasImpersonationTarget ? call.ImpersonationTarget : null),
        Logger = loggerFactory.CreateLogger("Reelay.Providers." + call.ProviderKey),
    };
}
