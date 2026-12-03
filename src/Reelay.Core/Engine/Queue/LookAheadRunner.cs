using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Core.Data;
using Reelay.Core.Engine.Selection;
using Reelay.Core.Entities;
using Reelay.Core.Options;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Engine.Queue;

/// <summary>
/// While an episode downloads, resolves the request's next pending episode with the same provider and
/// parks the answer in <see cref="LookAheadCache"/>, so the next job can start downloading immediately.
/// </summary>
public sealed class LookAheadRunner(
    IServiceScopeFactory scopeFactory,
    HedgedResolver hedgedResolver,
    StreamChooser chooser,
    LookAheadCache cache,
    IOptionsMonitor<SelectionOptions> options,
    TimeProvider time,
    ILogger<LookAheadRunner> logger)
{
    public bool AppliesTo(DownloadJob job) => options.CurrentValue.LookAhead && job.Request.Kind == MediaKind.Tv;

    public async Task RunAsync(DownloadJob current, string providerKey, CancellationToken ct)
    {
        try
        {
            var next = await FindNextJobAsync(current, ct).ConfigureAwait(false);
            if (next is null || cache.Contains(next.Id) || !cache.TryBegin(next.Id))
                return;
            try
            {
                var session = new ResolveSession(next.Id, next.ToMediaRef(), chooser.For(next.Request), null);
                var r = await hedgedResolver.ResolveOneAsync(session, providerKey, ct).ConfigureAwait(false);
                if (r is not null)
                {
                    cache.Store(next.Id, providerKey, r.Result);
                    logger.LogInformation("Look-ahead: {Media} resolved via {Provider}", session.Media, providerKey);
                }
            }
            finally
            {
                cache.End(next.Id);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Look-ahead failed");
        }
    }

    /// <summary>The next pending episode after the current one (or the first pending one before it).</summary>
    private async Task<DownloadJob?> FindNextJobAsync(DownloadJob current, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReelayDbContext>();
        var pending = await db.Jobs.AsNoTracking().Include(j => j.Request)
            .Where(j => j.RequestId == current.RequestId && j.Id != current.Id && j.Status == JobStatus.Pending && j.OutputPath == null)
            .ToListAsync(ct).ConfigureAwait(false);
        var soon = time.GetUtcNow().AddMinutes(1);
        return pending
            .Where(j => j.NotBefore is null || j.NotBefore <= soon)
            .OrderBy(j => j.SortOrder > current.SortOrder ? 0 : 1)
            .ThenBy(j => j.SortOrder)
            .FirstOrDefault();
    }
}
