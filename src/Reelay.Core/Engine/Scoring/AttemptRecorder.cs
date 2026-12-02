using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Core.Data;
using Reelay.Core.Entities;
using Reelay.Core.Options;
using Reelay.Core.Services;

namespace Reelay.Core.Engine.Scoring;

/// <summary>
/// Persists attempts (own DbContext scope, so it is safe to call from parallel resolves) and maintains
/// <see cref="ProviderState.ConsecutiveFailures"/>/<see cref="ProviderState.CooldownUntil"/>:
/// a bad outcome increments the counter; reaching <c>Scoring:CooldownFailures</c> starts a cooldown of
/// <c>Scoring:CooldownMinutes</c> and resets the counter; a delivered file (Validate/Success) resets the
/// counter and ends any cooldown. Neutral outcomes change nothing.
/// </summary>
public sealed class AttemptRecorder(
    IServiceScopeFactory scopeFactory,
    IProviderScorer scorer,
    IProviderRegistry registry,
    IOptionsMonitor<ScoringOptions> options,
    TimeProvider time,
    ILogger<AttemptRecorder> logger) : IAttemptRecorder
{
    private readonly SemaphoreSlim _stateLock = new(1, 1);

    public async Task RecordAsync(ProviderAttempt attempt, CancellationToken cancellationToken = default)
    {
        try
        {
            if (attempt.Detail is { Length: > 500 })
                attempt.Detail = attempt.Detail[..500];

            // Serialised so concurrent attempts of the same provider don't lose counter updates.
            await _stateLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ReelayDbContext>();
                db.Attempts.Add(attempt);

                var bad = ScoreCalculator.IsBad(attempt.Outcome);
                var delivered = ScoreCalculator.IsDelivery(attempt);
                if (bad || delivered)
                {
                    var state = await db.ProviderStates.FindAsync([attempt.ProviderKey], CancellationToken.None).ConfigureAwait(false);
                    if (state is null)
                    {
                        state = new ProviderState
                        {
                            Key = attempt.ProviderKey,
                            IsEnabled = registry.Get(attempt.ProviderKey)?.Provider.Descriptor.EnabledByDefault ?? true,
                        };
                        db.ProviderStates.Add(state);
                    }

                    ApplyOutcome(state, attempt, options.CurrentValue, time.GetUtcNow());
                }

                await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _stateLock.Release();
            }

            scorer.Invalidate();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record attempt of {Provider} ({Stage}/{Outcome})", attempt.ProviderKey, attempt.Stage, attempt.Outcome);
        }
    }

    public static void ApplyOutcome(ProviderState state, ProviderAttempt attempt, ScoringOptions options, DateTimeOffset now)
    {
        if (ScoreCalculator.IsDelivery(attempt))
        {
            state.ConsecutiveFailures = 0;
            state.CooldownUntil = null;
            return;
        }

        if (!ScoreCalculator.IsBad(attempt.Outcome))
            return;

        state.ConsecutiveFailures++;
        if (options.CooldownFailures > 0 && state.ConsecutiveFailures >= options.CooldownFailures)
        {
            state.CooldownUntil = now.AddMinutes(Math.Max(0, options.CooldownMinutes));
            state.ConsecutiveFailures = 0;
        }
    }
}
