using System.Collections.Concurrent;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Engine.Queue;

/// <summary>Auto-reset signal: any number of Notify calls before a wait wake it once.</summary>
public sealed class QueueSignal : IQueueSignal, IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(0, 1);

    public void Notify()
    {
        try { _semaphore.Release(); }
        catch (SemaphoreFullException) { }
    }

    public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        await _semaphore.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);

    public void Dispose() => _semaphore.Dispose();
}

public sealed class JobProgressTracker : IJobProgressTracker
{
    private readonly ConcurrentDictionary<Guid, DownloadProgress> _progress = new();

    public void Report(Guid jobId, DownloadProgress progress) => _progress[jobId] = progress;
    public DownloadProgress? Get(Guid jobId) => _progress.TryGetValue(jobId, out var p) ? p : null;
    public void Clear(Guid jobId) => _progress.TryRemove(jobId, out _);
}

/// <summary>Cancellation handles of the jobs currently being processed (so cancelling a request stops its job).</summary>
public sealed class RunningJobs
{
    private readonly ConcurrentDictionary<Guid, (Guid RequestId, CancellationTokenSource Cts)> _jobs = new();

    public void Register(Guid jobId, Guid requestId, CancellationTokenSource cts) => _jobs[jobId] = (requestId, cts);
    public void Unregister(Guid jobId) => _jobs.TryRemove(jobId, out _);

    public bool IsRequestRunning(Guid requestId) => _jobs.Values.Any(j => j.RequestId == requestId);

    public int Count => _jobs.Count;

    /// <summary>Cancels every running job of the request; returns how many.</summary>
    public int CancelRequest(Guid requestId)
    {
        var n = 0;
        foreach (var (_, job) in _jobs.Where(j => j.Value.RequestId == requestId))
        {
            try { job.Cts.Cancel(); n++; }
            catch (ObjectDisposedException) { }
        }
        return n;
    }
}

/// <summary>
/// Streams resolved ahead of time for a request's next job (see design "Look-ahead"). In memory only;
/// an entry is used once and only while young and not past the stream's own expiry.
/// </summary>
public sealed class LookAheadCache(TimeProvider time)
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    /// <summary>Signed URLs must stay valid at least this long for the entry to be worth using.</summary>
    public static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(1);

    public sealed record Entry(string ProviderKey, ResolveResult Result, DateTimeOffset StoredAt);

    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();
    private readonly ConcurrentDictionary<Guid, byte> _inFlight = new();

    public void Store(Guid jobId, string providerKey, ResolveResult result)
    {
        _entries[jobId] = new Entry(providerKey, result, time.GetUtcNow());
        Prune();
    }

    /// <summary>Removes and returns a usable entry for the job.</summary>
    public Entry? Take(Guid jobId)
    {
        if (!_entries.TryRemove(jobId, out var entry))
            return null;
        var now = time.GetUtcNow();
        if (now - entry.StoredAt > MaxAge)
            return null;
        var streams = entry.Result.Streams.Where(s => s.ExpiresAt is null || s.ExpiresAt > now + ExpiryMargin).ToList();
        if (streams.Count == 0)
            return null;
        return entry with { Result = entry.Result with { Streams = streams } };
    }

    public bool Contains(Guid jobId) => _entries.ContainsKey(jobId);

    /// <summary>Guards against resolving the same job twice concurrently; release with <see cref="End"/>.</summary>
    public bool TryBegin(Guid jobId) => _inFlight.TryAdd(jobId, 0);
    public void End(Guid jobId) => _inFlight.TryRemove(jobId, out _);

    private void Prune()
    {
        var now = time.GetUtcNow();
        foreach (var (id, e) in _entries)
        {
            if (now - e.StoredAt > MaxAge)
                _entries.TryRemove(id, out _);
        }
    }
}
