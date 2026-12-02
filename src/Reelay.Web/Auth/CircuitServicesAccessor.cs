using Microsoft.AspNetCore.Components.Server.Circuits;

namespace Reelay.Web.Auth;

/// <summary>
/// Gives code running outside the circuit's DI scope (HttpClient message handlers) access to the circuit's
/// services. The documented pattern for Blazor Server: an AsyncLocal set for every inbound circuit activity.
/// </summary>
public sealed class CircuitServicesAccessor
{
    private static readonly AsyncLocal<IServiceProvider?> Current = new();

    public IServiceProvider? Services
    {
        get => Current.Value;
        set => Current.Value = value;
    }
}

/// <summary>Sets <see cref="CircuitServicesAccessor"/> for circuit activity and captures the user's tokens when the circuit connects.</summary>
public sealed class ReelayCircuitHandler(
    IServiceProvider services,
    CircuitServicesAccessor accessor,
    TokenStore tokenStore) : CircuitHandler
{
    public override Func<CircuitInboundActivityContext, Task> CreateInboundActivityHandler(
        Func<CircuitInboundActivityContext, Task> next) =>
        async context =>
        {
            accessor.Services = services;
            await next(context);
        };

    public override Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        accessor.Services = services;
        return Task.CompletedTask;
    }

    // Runs on start and on every reconnect, with the SignalR connection's HttpContext (its cookie may hold fresher tokens).
    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken) =>
        tokenStore.CaptureFromHttpContextAsync();
}
