using Reelay.Contracts;
using Reelay.Core.Entities;
using Reelay.Core.Options;
using Reelay.Core.Services;

namespace Reelay.Core.Engine.Scoring;

/// <summary>
/// Pure credibility-score math (docs/design.md "Credibility score").
/// <list type="bullet">
/// <item>Each attempt weighs <c>w = 0.5^(age / HalfLifeDays)</c>; only attempts inside WindowDays count.</item>
/// <item>reliability = (S + 2) / (S + F + 4). S = Σw of delivered files (Validate/Success). F = Σw·severity of bad
///   outcomes: resolve Blocked/Error 1, resolve Unreachable 0.5, download failures 0.5 + 0.5·progress,
///   validation Rejected 1. NotAvailable, Expired, ImportFailed, LocalError, Cancelled are neutral.</item>
/// <item>availability = 1 − (NA + 1) / (R + 2), R = Σw of resolves that answered Success or NotAvailable.</item>
/// <item>speed = mean of (fastest median resolve / own median resolve) and (own median throughput / best
///   median throughput) across the scored providers; 0.5 without data.</item>
/// </list>
/// </summary>
public static class ScoreCalculator
{
    public const double Neutral = 0.5;

    public static bool IsBad(AttemptOutcome outcome) => outcome is
        AttemptOutcome.Blocked or AttemptOutcome.Unreachable or AttemptOutcome.Error or
        AttemptOutcome.PartialFailure or AttemptOutcome.Rejected;

    /// <summary>A delivered (downloaded and validated) file.</summary>
    public static bool IsDelivery(ProviderAttempt a) => a.Stage == AttemptStage.Validate && a.Outcome == AttemptOutcome.Success;

    /// <summary>How much a bad outcome counts as failure (0 = neutral).</summary>
    public static double FailureWeight(ProviderAttempt a)
    {
        if (!IsBad(a.Outcome))
            return 0;
        return a.Stage switch
        {
            AttemptStage.Download => 0.5 + 0.5 * Math.Clamp(a.Progress ?? 0, 0, 1),
            AttemptStage.Resolve when a.Outcome == AttemptOutcome.Unreachable => 0.5,
            _ => 1,
        };
    }

    public static double RecencyWeight(DateTimeOffset at, DateTimeOffset now, double halfLifeDays)
    {
        var ageDays = Math.Max(0, (now - at).TotalDays);
        return halfLifeDays <= 0 ? 1 : Math.Pow(0.5, ageDays / halfLifeDays);
    }

    public static IReadOnlyDictionary<string, ProviderScore> Compute(
        IEnumerable<string> keys,
        IEnumerable<ProviderAttempt> attempts,
        IReadOnlyDictionary<string, ProviderState> states,
        ScoringOptions options,
        DateTimeOffset now)
    {
        var windowStart = now.AddDays(-Math.Max(1, options.WindowDays));
        var byKey = attempts
            .Where(a => a.At >= windowStart && a.At <= now.AddMinutes(5))
            .GroupBy(a => a.ProviderKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var allKeys = keys.Concat(byKey.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var raw = allKeys.ToDictionary(k => k, k => Raw(byKey.GetValueOrDefault(k) ?? [], options, now), StringComparer.OrdinalIgnoreCase);

        var resolveMedians = raw.Values.Select(r => r.MedianResolveMs).Where(v => v is > 0).Select(v => v!.Value).ToList();
        var throughputs = raw.Values.Select(r => r.MedianThroughput).Where(v => v is > 0).Select(v => v!.Value).ToList();
        var fastestResolve = resolveMedians.Count > 0 ? resolveMedians.Min() : (double?)null;
        var bestThroughput = throughputs.Count > 0 ? throughputs.Max() : (double?)null;

        var result = new Dictionary<string, ProviderScore>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in allKeys)
        {
            var r = raw[key];
            var components = new List<double>();
            if (r.MedianResolveMs is > 0 && fastestResolve is > 0)
                components.Add(fastestResolve.Value / r.MedianResolveMs.Value);
            if (r.MedianThroughput is > 0 && bestThroughput is > 0)
                components.Add(r.MedianThroughput.Value / bestThroughput.Value);
            var speed = components.Count > 0 ? components.Average() : Neutral;

            var score = options.ReliabilityWeight * r.Reliability + options.SpeedWeight * speed + options.AvailabilityWeight * r.Availability;
            var state = states.GetValueOrDefault(key);
            result[key] = new ProviderScore(key, score, r.Reliability, speed, r.Availability, state?.CooldownUntil, r.Stats);
        }

        return result;
    }

    private sealed record RawScore(double Reliability, double Availability, double? MedianResolveMs, double? MedianThroughput, ProviderStatsDto Stats);

    private static RawScore Raw(List<ProviderAttempt> attempts, ScoringOptions options, DateTimeOffset now)
    {
        double successes = 0, failures = 0, resolves = 0, notAvailable = 0;
        foreach (var a in attempts)
        {
            var w = RecencyWeight(a.At, now, options.HalfLifeDays);
            if (IsDelivery(a))
                successes += w;
            failures += w * FailureWeight(a);
            if (a.Stage == AttemptStage.Resolve && a.Outcome is AttemptOutcome.Success or AttemptOutcome.NotAvailable)
            {
                resolves += w;
                if (a.Outcome == AttemptOutcome.NotAvailable)
                    notAvailable += w;
            }
        }

        var reliability = (successes + 2) / (successes + failures + 4);
        var availability = 1 - (notAvailable + 1) / (resolves + 2);

        var resolveMs = attempts.Where(a => a.Stage == AttemptStage.Resolve && a.Outcome == AttemptOutcome.Success && a.DurationMs > 0)
            .Select(a => (double)a.DurationMs).ToList();
        var downloads = attempts.Where(a => a.Stage == AttemptStage.Download && a.Outcome == AttemptOutcome.Success).ToList();
        var throughput = downloads.Where(a => a.BytesPerSecond is > 0).Select(a => a.BytesPerSecond!.Value).ToList();

        var stats = new ProviderStatsDto(
            Attempts: attempts.Count(a => a.Outcome != AttemptOutcome.Cancelled),
            Successes: attempts.Count(IsDelivery),
            Failures: attempts.Count(a => IsBad(a.Outcome)),
            NotAvailable: attempts.Count(a => a.Outcome == AttemptOutcome.NotAvailable),
            MedianResolveMs: Median(resolveMs),
            MedianDownloadSeconds: Median(downloads.Where(a => a.DurationMs > 0).Select(a => a.DurationMs / 1000d).ToList()),
            AverageBytesPerSecond: throughput.Count > 0 ? throughput.Average() : null,
            LastSuccessAt: attempts.Where(IsDelivery).Select(a => (DateTimeOffset?)a.At).Max(),
            LastFailureAt: attempts.Where(a => IsBad(a.Outcome)).Select(a => (DateTimeOffset?)a.At).Max());

        return new RawScore(reliability, availability, Median(resolveMs), Median(throughput), stats);
    }

    public static double? Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0)
            return null;
        var sorted = values.Order().ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }
}
