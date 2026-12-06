using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Reelay.Core.Entities;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Engine.Selection;

public sealed record TimedResolve(string ProviderKey, ResolveResult Result, long DurationMs, bool Cancelled);

/// <summary>
/// Calls one provider with a timeout and sanitizes its answer. Never throws: exceptions become Error, timeouts Unreachable.
/// </summary>
public sealed class ProviderResolver(IProviderRegistry registry, StreamSanitizer sanitizer, ILogger<ProviderResolver> logger)
{
    public async Task<TimedResolve> ResolveAsync(string key, MediaRef media, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var provider = registry.Get(key);
        if (provider is null)
            return new TimedResolve(key, ResolveResult.Fail(ResolveOutcome.Error, "unknown provider"), 0, false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout > TimeSpan.Zero)
            timeoutCts.CancelAfter(timeout);
        try
        {
            var context = registry.CreateContext(key);
            var result = await provider.Provider.ResolveAsync(media, context, timeoutCts.Token)
                .WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            result = await sanitizer.SanitizeAsync(key, result ?? ResolveResult.Fail(ResolveOutcome.Error, "provider returned null"), timeoutCts.Token)
                .ConfigureAwait(false);
            if (result.Outcome == ResolveOutcome.Success && result.Streams.Count == 0)
                result = ResolveResult.NotFound("no streams");
            return new TimedResolve(key, result, stopwatch.ElapsedMilliseconds, false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new TimedResolve(key, ResolveResult.Fail(ResolveOutcome.Error, "cancelled"), stopwatch.ElapsedMilliseconds, true);
        }
        catch (OperationCanceledException)
        {
            return new TimedResolve(key, ResolveResult.Fail(ResolveOutcome.Unreachable, $"resolve timed out after {timeout.TotalSeconds:0}s"), stopwatch.ElapsedMilliseconds, false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Provider {Key} threw while resolving {Media}", key, media);
            return new TimedResolve(key, ResolveResult.Fail(ResolveOutcome.Error, $"{ex.GetType().Name}: {ex.Message}"), stopwatch.ElapsedMilliseconds, false);
        }
    }

    public static AttemptOutcome ToAttemptOutcome(ResolveOutcome outcome) => outcome switch
    {
        ResolveOutcome.Success => AttemptOutcome.Success,
        ResolveOutcome.NotAvailable => AttemptOutcome.NotAvailable,
        ResolveOutcome.Blocked => AttemptOutcome.Blocked,
        ResolveOutcome.Unreachable => AttemptOutcome.Unreachable,
        _ => AttemptOutcome.Error,
    };

    public static ProviderAttempt ToAttempt(TimedResolve r, Guid? jobId, ResolvedStream? chosen, DateTimeOffset at) => new()
    {
        ProviderKey = r.ProviderKey,
        JobId = jobId,
        Stage = AttemptStage.Resolve,
        Outcome = r.Cancelled ? AttemptOutcome.Cancelled : ToAttemptOutcome(r.Result.Outcome),
        Height = chosen?.Height,
        DurationMs = r.DurationMs,
        Detail = r.Cancelled ? "cancelled (another candidate won)" : r.Result.Detail ?? chosen?.Label,
        At = at,
    };
}
