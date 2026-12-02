using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reelay.Core.Data;
using Reelay.Core.Options;
using Reelay.Core.Services;

namespace Reelay.Core.Engine.Scoring;

/// <summary>Computes scores from <c>ProviderAttempts</c> in memory and caches them for a minute.</summary>
public sealed class ProviderScorer(
    IServiceScopeFactory scopeFactory,
    IProviderRegistry registry,
    IOptionsMonitor<ScoringOptions> options,
    TimeProvider time) : IProviderScorer
{
    public static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private (IReadOnlyDictionary<string, ProviderScore> Scores, DateTimeOffset At)? _cache;

    public async Task<IReadOnlyDictionary<string, ProviderScore>> GetScoresAsync(CancellationToken cancellationToken)
    {
        var cached = _cache;
        var now = time.GetUtcNow();
        if (cached is { } c && now - c.At < CacheDuration)
            return c.Scores;

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cached = _cache;
            if (cached is { } c2 && now - c2.At < CacheDuration)
                return c2.Scores;

            var o = options.CurrentValue;
            var from = now.AddDays(-Math.Max(1, o.WindowDays));
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReelayDbContext>();
            var attempts = await db.Attempts.AsNoTracking().Where(a => a.At >= from).ToListAsync(cancellationToken).ConfigureAwait(false);
            var states = await db.ProviderStates.AsNoTracking().ToDictionaryAsync(s => s.Key, StringComparer.OrdinalIgnoreCase, cancellationToken).ConfigureAwait(false);
            var scores = ScoreCalculator.Compute(registry.All.Select(p => p.Key), attempts, states, o, now);
            _cache = (scores, now);
            return scores;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<string?> GetBestAsync(IEnumerable<string> keys, CancellationToken cancellationToken)
    {
        var list = keys.ToList();
        if (list.Count == 0)
            return null;
        var scores = await GetScoresAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        return Rank(list, scores, now).First();
    }

    /// <summary>Cooled-off last, then score descending; ties keep the input order (admin priority).</summary>
    public static IEnumerable<string> Rank(IReadOnlyList<string> keys, IReadOnlyDictionary<string, ProviderScore> scores, DateTimeOffset now) =>
        keys.Select((k, i) => (Key: k, Index: i, Score: scores.GetValueOrDefault(k)))
            .OrderBy(x => x.Score?.InCooldown(now) == true ? 1 : 0)
            .ThenByDescending(x => x.Score?.Score ?? DefaultScore)
            .ThenBy(x => x.Index)
            .Select(x => x.Key);

    /// <summary>Score of a provider without any history with default weights (all components neutral).</summary>
    public const double DefaultScore = ScoreCalculator.Neutral;

    public void Invalidate() => _cache = null;
}
