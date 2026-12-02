using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reelay.Core.Data;
using Reelay.Core.Entities;
using Reelay.Core.Services;

namespace Reelay.Core.Engine.Queue;

/// <summary>Live progress to the tracker; to the database at most every 2 s (own context, Progress column only).</summary>
public sealed class JobProgressSink(Guid jobId, IJobProgressTracker tracker, IServiceScopeFactory scopeFactory, TimeProvider time) : IProgress<DownloadProgress>
{
    public static readonly TimeSpan DatabaseInterval = TimeSpan.FromSeconds(2);

    private DateTimeOffset _lastWrite = DateTimeOffset.MinValue;
    private int _writing;

    public void Report(DownloadProgress value)
    {
        tracker.Report(jobId, value);
        var now = time.GetUtcNow();
        if (now - _lastWrite < DatabaseInterval || Interlocked.Exchange(ref _writing, 1) == 1)
            return;
        _lastWrite = now;
        _ = WriteAsync(Math.Clamp(value.Fraction, 0, 1));
    }

    private async Task WriteAsync(double fraction)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReelayDbContext>();
            await db.Jobs.Where(j => j.Id == jobId && j.Status == JobStatus.Downloading)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.Progress, fraction)).ConfigureAwait(false);
        }
        catch (Exception) { /* cosmetic */ }
        finally
        {
            Interlocked.Exchange(ref _writing, 0);
        }
    }
}
