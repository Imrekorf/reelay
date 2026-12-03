using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reelay.Contracts;
using Reelay.Core.Data;
using Reelay.Core.Engine.Queue;
using Reelay.Core.Entities;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Requests;

/// <summary>
/// Request lifecycle. Duplicate rule: a (kind, TMDB id) media never gets two non-terminal jobs for the same
/// item (movie / season+episode). Creating a request for media that already has an open request
/// (Pending/Active) adds only the missing items to that request and returns it (its provider choice is kept);
/// when nothing is missing, the open request is returned unchanged. Otherwise a new request is created
/// (items already queued in another open request are skipped).
/// </summary>
public sealed class RequestService(
    ReelayDbContext db,
    IProviderRegistry registry,
    IMetadataService metadata,
    IQueueSignal signal,
    IJobProgressTracker tracker,
    RunningJobs runningJobs,
    TimeProvider time,
    ILogger<RequestService> logger) : IRequestService
{
    public const int MaxAttemptsInDetails = 200;
    public const int MaxMinHeight = 4320;

    public async Task<RequestDetailsDto> CreateAsync(CreateRequestDto dto, RequestSource source, string? user, CancellationToken cancellationToken)
    {
        var kind = dto.Kind.ToEntity();
        var preferred = string.IsNullOrWhiteSpace(dto.PreferredProviderKey) ? null : dto.PreferredProviderKey.Trim();
        if (preferred is not null)
        {
            var p = registry.Get(preferred) ?? throw new RequestValidationException($"Unknown provider '{preferred}'.");
            if (!p.Provider.Descriptor.Supports(kind))
                throw new RequestValidationException($"Provider '{preferred}' does not support {dto.Kind}.");
            preferred = p.Key;
        }

        var allowed = new List<string>();
        foreach (var key in (dto.AllowedProviderKeys ?? []).Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()))
        {
            var p = registry.Get(key) ?? throw new RequestValidationException($"Unknown provider '{key}'.");
            if (!allowed.Contains(p.Key))
                allowed.Add(p.Key);
        }
        if (allowed.Count > 0 && !allowed.Any(k => registry.Get(k)!.Provider.Descriptor.Supports(kind)))
            throw new RequestValidationException($"None of the allowed providers supports {dto.Kind}.");

        if (dto.MinHeight is < 0 or > MaxMinHeight)
            throw new RequestValidationException($"Minimum quality must be between 0 (any) and {MaxMinHeight}p.");

        var details = await metadata.GetDetailsAsync(kind, dto.TmdbId, cancellationToken).ConfigureAwait(false)
                      ?? throw new RequestValidationException($"Unknown TMDB id {dto.TmdbId} ({dto.Kind}).");

        IReadOnlyList<JobItem> items = kind == MediaKind.Movie
            ? [new JobItem(null, null, null, details.RuntimeMinutes)]
            : ExpandEpisodes(details, dto.Seasons);
        if (items.Count == 0)
            throw new RequestValidationException("No aired episodes selected.");

        // De-duplication against open jobs of the same media.
        var openStatuses = new[] { JobStatus.Pending, JobStatus.Resolving, JobStatus.Downloading, JobStatus.Importing };
        var queued = await db.Jobs.AsNoTracking()
            .Where(j => j.Request.Kind == kind && j.Request.TmdbId == dto.TmdbId && openStatuses.Contains(j.Status))
            .Select(j => new { j.Season, j.Episode })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var queuedSet = queued.Select(q => (q.Season ?? 0, q.Episode ?? 0)).ToHashSet();
        var missing = items.Where(i => !queuedSet.Contains((i.Season ?? 0, i.Episode ?? 0))).ToList();

        var open = await db.Requests.Include(r => r.Jobs)
            .Where(r => r.Kind == kind && r.TmdbId == dto.TmdbId && (r.Status == RequestStatus.Pending || r.Status == RequestStatus.Active))
            .OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        var now = time.GetUtcNow();
        MediaRequest request;
        if (open is not null)
        {
            request = open;
            if (missing.Count == 0)
                return (await GetAsync(request.Id, cancellationToken).ConfigureAwait(false))!;
            logger.LogInformation("Extending open request {Request} for {Title} with {Count} items", request.Id, request.Title, missing.Count);
        }
        else
        {
            if (missing.Count == 0)
                throw new RequestValidationException("Everything selected is already queued.");
            request = new MediaRequest
            {
                Kind = kind,
                TmdbId = dto.TmdbId,
                ImdbId = details.ImdbId,
                Title = details.Title,
                Year = details.ReleaseDate?.Year,
                PosterUrl = details.PosterUrl,
                RuntimeMinutes = details.RuntimeMinutes,
                PreferredProviderKey = preferred,
                AllowedProviderKeys = allowed,
                MinHeight = dto.MinHeight,
                Source = source,
                RequestedBy = user,
                Status = RequestStatus.Pending,
                CreatedAt = now,
            };
            db.Requests.Add(request);
        }

        foreach (var item in missing)
        {
            var job = new DownloadJob
            {
                RequestId = request.Id,
                Request = request,
                Season = item.Season,
                Episode = item.Episode,
                EpisodeTitle = item.Title,
                RuntimeMinutes = item.RuntimeMinutes ?? details.RuntimeMinutes,
                SortOrder = item.Season is { } s && item.Episode is { } e ? s * 1000 + e : 0,
                CreatedAt = now,
            };
            db.Jobs.Add(job);
            request.Jobs.Add(job);
        }

        RequestStatusUpdater.Apply(request, now);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        signal.Notify();
        return (await GetAsync(request.Id, cancellationToken).ConfigureAwait(false))!;
    }

    public sealed record JobItem(int? Season, int? Episode, string? Title, int? RuntimeMinutes);

    /// <summary>
    /// TV selection → episodes. Null/empty selection = every aired episode of every season except season 0
    /// (specials). A selected season with no episode list = all its aired episodes (season 0 included when
    /// explicitly selected). Unaired episodes are skipped; unknown seasons/episodes are a validation error.
    /// Result is ordered by season, episode and distinct.
    /// </summary>
    public static IReadOnlyList<JobItem> ExpandEpisodes(MediaDetailsDto details, IReadOnlyList<SeasonSelectionDto>? selection)
    {
        var result = new List<JobItem>();
        if (selection is null || selection.Count == 0)
        {
            foreach (var season in details.Seasons.Where(s => s.Season != 0))
                result.AddRange(season.Episodes.Where(e => e.Aired).Select(ToItem));
        }
        else
        {
            foreach (var pick in selection)
            {
                var season = details.Seasons.FirstOrDefault(s => s.Season == pick.Season)
                             ?? throw new RequestValidationException($"Season {pick.Season} does not exist.");
                if (pick.Episodes is null || pick.Episodes.Count == 0)
                {
                    result.AddRange(season.Episodes.Where(e => e.Aired).Select(ToItem));
                    continue;
                }

                foreach (var number in pick.Episodes)
                {
                    var episode = season.Episodes.FirstOrDefault(e => e.Episode == number)
                                  ?? throw new RequestValidationException($"S{pick.Season:00}E{number:00} does not exist.");
                    if (episode.Aired)
                        result.Add(ToItem(episode));
                }
            }
        }

        return result
            .DistinctBy(i => (i.Season, i.Episode))
            .OrderBy(i => i.Season).ThenBy(i => i.Episode)
            .ToList();

        static JobItem ToItem(EpisodeDto e) => new(e.Season, e.Episode, e.Title, e.RuntimeMinutes);
    }

    public async Task<PagedResult<RequestSummaryDto>> ListAsync(RequestStatusDto? status, int page, int pageSize, CancellationToken cancellationToken)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var query = db.Requests.AsNoTracking();
        if (status is { } s)
        {
            var entityStatus = s.ToEntity();
            query = query.Where(r => r.Status == entityStatus);
        }

        var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await query
            .OrderByDescending(r => r.CreatedAt)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Include(r => r.Jobs)
            .AsSplitQuery()
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var r in items)
            ApplyLiveProgress(r);
        return new PagedResult<RequestSummaryDto>(items.Select(RequestMapping.ToSummary).ToList(), page, pageSize, total);
    }

    public async Task<RequestDetailsDto?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var request = await db.Requests.AsNoTracking().Include(r => r.Jobs)
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (request is null)
            return null;

        var jobIds = request.Jobs.Select(j => (Guid?)j.Id).ToList();
        var attempts = await db.Attempts.AsNoTracking()
            .Where(a => jobIds.Contains(a.JobId))
            .OrderByDescending(a => a.At).ThenByDescending(a => a.Id)
            .Take(MaxAttemptsInDetails)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var jobs = request.Jobs.OrderBy(j => j.SortOrder).Select(j => RequestMapping.ToDto(j, tracker.Get(j.Id))).ToList();
        ApplyLiveProgress(request);
        return new RequestDetailsDto(
            RequestMapping.ToSummary(request),
            request.AllowedProviderKeys,
            jobs,
            attempts.Select(RequestMapping.ToDto).ToList());
    }

    public async Task<bool> CancelAsync(Guid id, CancellationToken cancellationToken)
    {
        var request = await db.Requests.Include(r => r.Jobs).FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (request is null)
            return false;

        // Stop the running job first; its processor marks it Cancelled and cleans staging.
        runningJobs.CancelRequest(id);
        var now = time.GetUtcNow();
        foreach (var job in request.Jobs.Where(j => j.Status is JobStatus.Pending || j.Status.IsActive()))
        {
            job.Status = JobStatus.Cancelled;
            job.CompletedAt = now;
        }
        if (request.Status != RequestStatus.Completed)
        {
            request.Status = RequestStatus.Cancelled;
            request.CompletedAt ??= now;
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> RetryAsync(Guid id, CancellationToken cancellationToken)
    {
        var request = await db.Requests.Include(r => r.Jobs).FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (request is null)
            return false;

        foreach (var job in request.Jobs.Where(j => j.Status is JobStatus.Failed or JobStatus.Cancelled))
        {
            job.Status = JobStatus.Pending;
            job.Attempts = 0;
            job.NotBefore = null;
            job.LastError = null;
            job.Progress = 0;
            job.CompletedAt = null;
        }
        // Pending jobs in backoff run now too.
        foreach (var job in request.Jobs.Where(j => j.Status == JobStatus.Pending))
            job.NotBefore = null;

        if (request.Status == RequestStatus.Cancelled)
            request.Status = RequestStatus.Pending;
        RequestStatusUpdater.Apply(request, time.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        signal.Notify();
        return true;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var request = await db.Requests.FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (request is null)
            return false;
        runningJobs.CancelRequest(id);
        db.Requests.Remove(request); // cascades to jobs; attempts keep their (dangling) JobId as history
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private void ApplyLiveProgress(MediaRequest request)
    {
        foreach (var job in request.Jobs.Where(j => j.Status == JobStatus.Downloading))
        {
            if (tracker.Get(job.Id) is { } live)
                job.Progress = Math.Clamp(live.Fraction, 0, 1);
        }
    }
}
