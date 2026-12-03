using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Core.Engine.Queue;
using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Engine.Selection;

public sealed record ResolvedCandidate(string Key, ResolveResult Result, ResolvedStream Stream);

/// <summary>Per-job resolve state: the look-ahead result and usable answers of hedge losers.</summary>
public sealed class ResolveSession(Guid jobId, MediaRef media, QualityRequirement quality, LookAheadCache.Entry? lookAhead)
{
    public Guid JobId { get; } = jobId;
    public MediaRef Media { get; } = media;
    public QualityRequirement Quality { get; } = quality;
    public string? LastError { get; set; }

    private LookAheadCache.Entry? _lookAhead = lookAhead;
    private readonly Dictionary<string, ResolveResult> _spare = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The look-ahead answer only counts for the first candidate of the first plan.</summary>
    public ResolveResult? TakeReady(string key, bool isFirstCandidate)
    {
        var lookAhead = _lookAhead;
        if (isFirstCandidate)
            _lookAhead = null;
        if (isFirstCandidate && lookAhead is not null && string.Equals(lookAhead.ProviderKey, key, StringComparison.OrdinalIgnoreCase))
            return lookAhead.Result;
        return _spare.Remove(key, out var spare) ? spare : null;
    }

    public void KeepSpare(string key, ResolveResult result) => _spare[key] = result;
}

/// <summary>
/// Resolves plan candidates in order with hedging: when the newest running candidate has not answered
/// after Selection:HedgeAfterSeconds the next one starts too (at most two at a time). Completed answers
/// are examined in plan order, so the earlier candidate wins when both are in; a later candidate wins
/// when it answers usable while the earlier one is still running. Losers are cancelled; every real
/// resolve is recorded.
/// </summary>
public sealed class HedgedResolver(
    ProviderResolver resolver,
    IAttemptRecorder recorder,
    SourceCacheStore sourceCache,
    IOptionsMonitor<SelectionOptions> options,
    StreamChooser chooser,
    TimeProvider time,
    ILogger<HedgedResolver> logger)
{
    private sealed class Slot
    {
        public required int Index { get; init; }
        public required string Key { get; init; }
        public required Task<TimedResolve> Task { get; init; }
        public required long StartedAt { get; init; }
        public CancellationTokenSource? Cts { get; init; }
        public bool AlreadyRecorded { get; init; }
    }

    /// <summary>Failed candidates are added to <paramref name="exclude"/>.</summary>
    public async Task<ResolvedCandidate?> ResolveFirstUsableAsync(ResolveSession session, IReadOnlyList<string> plan, ISet<string> exclude, CancellationToken ct)
    {
        var running = new List<Slot>();
        var next = 0;
        Slot StartNext() => Start(session, plan[next], next++, ct);

        try
        {
            running.Add(StartNext());
            while (running.Count > 0)
            {
                if (await WaitForAnswerOrHedgeAsync(running, canHedge: next < plan.Count, ct).ConfigureAwait(false))
                {
                    logger.LogInformation("Job {Job}: {Provider} is slow, hedging with {Next}", session.JobId, running[^1].Key, plan[next]);
                    running.Add(StartNext());
                    continue;
                }

                foreach (var slot in running.Where(s => s.Task.IsCompleted).OrderBy(s => s.Index).ToList())
                {
                    running.Remove(slot);
                    var winner = await AcceptAsync(session, slot, exclude).ConfigureAwait(false);
                    if (winner is null)
                        continue;
                    await DismissLosersAsync(session, running, exclude).ConfigureAwait(false);
                    running.Clear();
                    return winner;
                }

                if (running.Count == 0 && next < plan.Count)
                    running.Add(StartNext());
            }
            return null;
        }
        finally
        {
            foreach (var slot in running)
                slot.Cts?.Cancel();
        }
    }

    /// <summary>Single resolve of one provider (expiry re-resolve), recorded.</summary>
    public async Task<ResolvedCandidate?> ResolveOneAsync(ResolveSession session, string key, CancellationToken ct)
    {
        var r = await resolver.ResolveAsync(key, session.Media, ResolveTimeout, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var stream = Choose(r, session.Quality);
        await RecordAsync(session, r, stream).ConfigureAwait(false);
        return stream is null ? null : new ResolvedCandidate(key, r.Result, stream);
    }

    private ResolvedStream? Choose(TimedResolve r, QualityRequirement quality)
    {
        if (r.Cancelled || r.Result.Outcome != ResolveOutcome.Success)
            return null;
        return chooser.Choose(r.Result.Streams, quality);
    }

    public async Task RecordAsync(ResolveSession session, TimedResolve r, ResolvedStream? chosen, string? detailPrefix = null)
    {
        var now = time.GetUtcNow();
        var attempt = ProviderResolver.ToAttempt(r, session.JobId, chosen ?? r.Result.Streams.FirstOrDefault(), now);
        if (detailPrefix is not null)
            attempt.Detail = attempt.Detail is null ? detailPrefix : $"{detailPrefix}: {attempt.Detail}";
        await recorder.RecordAsync(attempt).ConfigureAwait(false);
        if (!r.Cancelled && r.Result.Outcome is ResolveOutcome.Success or ResolveOutcome.NotAvailable)
            await sourceCache.UpsertAsync([SourceCacheStore.FromResolve(r.ProviderKey, session.Media, r.Result, now)]).ConfigureAwait(false);
    }

    private TimeSpan ResolveTimeout => TimeSpan.FromSeconds(Math.Max(1, options.CurrentValue.ResolveTimeoutSeconds));

    private Slot Start(ResolveSession session, string key, int index, CancellationToken ct)
    {
        var startedAt = time.GetTimestamp();
        if (session.TakeReady(key, index == 0) is { } ready)
        {
            logger.LogInformation("Job {Job}: using the prepared resolve of {Provider}", session.JobId, key);
            return new Slot { Index = index, Key = key, StartedAt = startedAt, AlreadyRecorded = true, Task = Task.FromResult(new TimedResolve(key, ready, 0, false)) };
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        return new Slot { Index = index, Key = key, StartedAt = startedAt, Cts = cts, Task = resolver.ResolveAsync(key, session.Media, ResolveTimeout, cts.Token) };
    }

    /// <returns>True when it is time to start the next candidate.</returns>
    private async Task<bool> WaitForAnswerOrHedgeAsync(List<Slot> running, bool canHedge, CancellationToken ct)
    {
        var waits = running.Select(s => (Task)s.Task).ToList();
        var hedgeAfter = options.CurrentValue.HedgeAfterSeconds;
        if (canHedge && hedgeAfter > 0 && running.Count < 2 && !running.Any(s => s.Task.IsCompleted))
        {
            var remaining = TimeSpan.FromSeconds(hedgeAfter) - time.GetElapsedTime(running.Max(s => s.StartedAt));
            if (remaining <= TimeSpan.Zero)
                return true;
            waits.Add(Task.Delay(remaining, time, ct));
        }

        await Task.WhenAny(waits).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return false;
    }

    private async Task<ResolvedCandidate?> AcceptAsync(ResolveSession session, Slot slot, ISet<string> exclude)
    {
        var r = await slot.Task.ConfigureAwait(false);
        slot.Cts?.Dispose();
        var stream = Choose(r, session.Quality);
        if (!slot.AlreadyRecorded)
            await RecordAsync(session, r, stream).ConfigureAwait(false);
        if (stream is not null)
        {
            logger.LogInformation("Job {Job}: {Provider} resolved {Label} ({Height}p)", session.JobId, slot.Key, stream.Label, stream.Height);
            return new ResolvedCandidate(slot.Key, r.Result, stream);
        }

        exclude.Add(slot.Key);
        session.LastError = r.Result.Outcome == ResolveOutcome.Success
            ? $"{slot.Key}: only streams below {session.Quality.MinHeight}p"
            : $"{slot.Key}: {r.Result.Outcome}{(r.Result.Detail is null ? "" : " – " + r.Result.Detail)}";
        return null;
    }

    /// <summary>Running losers are cancelled; usable answers are kept for a later round of this job.</summary>
    private async Task DismissLosersAsync(ResolveSession session, List<Slot> losers, ISet<string> exclude)
    {
        foreach (var loser in losers)
            loser.Cts?.Cancel();
        foreach (var loser in losers)
        {
            var r = await loser.Task.ConfigureAwait(false);
            loser.Cts?.Dispose();
            var stream = Choose(r, session.Quality);
            if (!loser.AlreadyRecorded)
                await RecordAsync(session, r, stream).ConfigureAwait(false);
            if (stream is not null)
                session.KeepSpare(r.ProviderKey, r.Result);
            else if (!r.Cancelled)
                exclude.Add(r.ProviderKey);
        }
    }
}
