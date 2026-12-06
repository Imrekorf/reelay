using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Reelay.Extensions;

/// <summary>
/// Runs <see cref="ExtensionUpdater"/> a minute after start, then every <see cref="ExtensionsOptions.UpdateCheckHours"/>
/// (0 turns it off).
/// </summary>
internal sealed class ExtensionUpdateService(
    IServiceScopeFactory scopes,
    IOptionsMonitor<ExtensionsOptions> options,
    TimeProvider time,
    ILogger<ExtensionUpdateService> logger) : BackgroundService
{
    private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DisabledPoll = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(StartDelay, time, stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            if (Interval is not null)
                await CheckAsync(stoppingToken).ConfigureAwait(false);
            await Task.Delay(Interval ?? DisabledPoll, time, stoppingToken).ConfigureAwait(false);
        }
    }

    private TimeSpan? Interval => options.CurrentValue.UpdateCheckHours is > 0 and var hours ? TimeSpan.FromHours(hours) : null;

    private async Task CheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ExtensionUpdater>().CheckAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Extension update check failed");
        }
    }
}
