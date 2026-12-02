using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Core.Data;
using Reelay.Core.Entities;
using Reelay.Core.Options;
using Reelay.Core.Services;

namespace Reelay.Core.Engine.Queue;

/// <summary>
/// Picks Pending jobs (NotBefore ≤ now) ordered by request CreatedAt then SortOrder and runs up to
/// Queue:MaxParallelJobs at once — at most one per request, so a request's episodes run in order and the
/// sticky provider / look-ahead apply. Woken by <see cref="IQueueSignal"/> or every PollIntervalSeconds.
/// </summary>
public sealed class QueueWorker(
    IServiceScopeFactory scopeFactory,
    IQueueSignal signal,
    RunningJobs runningJobs,
    IOptionsMonitor<QueueOptions> queueOptions,
    IOptionsMonitor<ScoringOptions> scoringOptions,
    TimeProvider time,
    ILogger<QueueWorker> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<Guid, (Guid RequestId, Task Task)> _running = new();
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        await ResetInterruptedJobsAsync(stoppingToken).ConfigureAwait(false);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PruneAsync(stoppingToken).ConfigureAwait(false);
                await StartJobsAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Queue loop failed");
            }

            try
            {
                await signal.WaitAsync(TimeSpan.FromSeconds(Math.Max(1, queueOptions.CurrentValue.PollIntervalSeconds)), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        try
        {
            await Task.WhenAll(_running.Values.Select(r => r.Task)).WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception) { /* shutting down */ }
    }

    /// <summary>Jobs interrupted by a restart go back to Pending.</summary>
    public async Task ResetInterruptedJobsAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReelayDbContext>();
            var n = await db.Jobs
                .Where(j => j.Status == JobStatus.Resolving || j.Status == JobStatus.Downloading || j.Status == JobStatus.Importing)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.Pending).SetProperty(j => j.Progress, 0d), cancellationToken)
                .ConfigureAwait(false);
            if (n > 0)
                logger.LogInformation("Reset {Count} interrupted jobs to Pending", n);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not reset interrupted jobs");
        }
    }

    private async Task StartJobsAsync(CancellationToken stoppingToken)
    {
        var free = Math.Max(1, queueOptions.CurrentValue.MaxParallelJobs) - _running.Count;
        if (free <= 0)
            return;

        var now = time.GetUtcNow();
        List<(Guid Id, Guid RequestId)> candidates;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReelayDbContext>();
            candidates = (await db.Jobs.AsNoTracking()
                    .Where(j => j.Status == JobStatus.Pending && (j.NotBefore == null || j.NotBefore <= now)
                                && j.Request.Status != RequestStatus.Cancelled)
                    .OrderBy(j => j.Request.CreatedAt).ThenBy(j => j.SortOrder)
                    .Select(j => new { j.Id, j.RequestId })
                    .Take(500)
                    .ToListAsync(stoppingToken).ConfigureAwait(false))
                .Select(x => (x.Id, x.RequestId))
                .ToList();
        }

        var busyRequests = _running.Values.Select(r => r.RequestId).ToHashSet();
        foreach (var (jobId, requestId) in candidates)
        {
            if (free <= 0)
                break;
            if (!busyRequests.Add(requestId) || _running.ContainsKey(jobId))
                continue;
            free--;
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var task = RunJobAsync(jobId, requestId, gate.Task, stoppingToken);
            _running[jobId] = (requestId, task);
            gate.SetResult();
        }
    }

    private async Task RunJobAsync(Guid jobId, Guid requestId, Task gate, CancellationToken stoppingToken)
    {
        await gate.ConfigureAwait(false); // registered in _running before it can finish
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        runningJobs.Register(jobId, requestId, cts);
        try
        {
            using var scope = scopeFactory.CreateScope();
            var processor = scope.ServiceProvider.GetRequiredService<JobProcessor>();
            await processor.ProcessAsync(jobId, cts.Token, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Job {Job} failed unexpectedly", jobId);
        }
        finally
        {
            runningJobs.Unregister(jobId);
            _running.TryRemove(jobId, out _);
            signal.Notify();
        }
    }

    private async Task PruneAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (now - _lastPrune < TimeSpan.FromDays(1))
            return;
        _lastPrune = now;
        try
        {
            var cutoff = now.AddDays(-Math.Max(1, scoringOptions.CurrentValue.RetentionDays));
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReelayDbContext>();
            var n = await db.Attempts.Where(a => a.At < cutoff).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            if (n > 0)
                logger.LogInformation("Pruned {Count} provider attempts older than {Cutoff:u}", n, cutoff);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Pruning attempts failed");
        }
    }
}
