using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reelay.Core.Data;
using Reelay.Core.Entities;

namespace Reelay.Core.Engine.Queue;

/// <summary>Derives <see cref="MediaRequest.Status"/>/<see cref="MediaRequest.CompletedAt"/> from its jobs.</summary>
public sealed class RequestStatusUpdater(IServiceScopeFactory scopeFactory, TimeProvider time, ILogger<RequestStatusUpdater> logger)
{
    public static RequestStatus Compute(RequestStatus current, IReadOnlyCollection<DownloadJob> jobs)
    {
        if (current == RequestStatus.Cancelled || jobs.Count == 0)
            return current;

        if (jobs.Any(j => j.Status is JobStatus.Resolving or JobStatus.Downloading or JobStatus.Importing or JobStatus.NeedsConfirmation))
            return RequestStatus.Active;

        var completed = jobs.Count(j => j.Status == JobStatus.Completed);
        var cancelled = jobs.Count(j => j.Status == JobStatus.Cancelled);
        if (jobs.Any(j => j.Status == JobStatus.Pending))
            return completed > 0 || jobs.Any(j => j.Status is JobStatus.Failed or JobStatus.Cancelled || j.Attempts > 0 || j.StartedAt is not null)
                ? RequestStatus.Active
                : RequestStatus.Pending;

        if (completed == jobs.Count)
            return RequestStatus.Completed;
        if (completed > 0)
            return RequestStatus.PartiallyCompleted;
        if (cancelled == jobs.Count)
            return RequestStatus.Cancelled;
        return RequestStatus.Failed;
    }

    public static bool IsTerminal(RequestStatus status) =>
        status is RequestStatus.Completed or RequestStatus.PartiallyCompleted or RequestStatus.Failed or RequestStatus.Cancelled;

    /// <summary>Applies <see cref="Compute"/> to a tracked request with loaded jobs.</summary>
    public static void Apply(MediaRequest request, DateTimeOffset now)
    {
        var status = Compute(request.Status, request.Jobs);
        request.Status = status;
        if (IsTerminal(status))
            request.CompletedAt ??= now;
        else
            request.CompletedAt = null;
    }

    public async Task UpdateAsync(Guid requestId, CancellationToken cancellationToken = default)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReelayDbContext>();
            var request = await db.Requests.Include(r => r.Jobs).FirstOrDefaultAsync(r => r.Id == requestId, cancellationToken).ConfigureAwait(false);
            if (request is null)
                return;
            Apply(request, time.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            logger.LogDebug(ex, "Could not update status of request {Request}", requestId);
        }
    }
}
