using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Core.Data;
using Reelay.Core.Engine.Selection;
using Reelay.Core.Entities;
using Reelay.Core.Infrastructure;
using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Engine.Queue;

/// <summary>
/// One job end to end: plan → (hedged) resolve → download → validate → import, falling back to the next
/// candidate on provider failures. Scoped; the <see cref="QueueWorker"/> resolves one per job.
/// </summary>
public sealed class JobProcessor(
    ReelayDbContext db,
    ISelectionPlanner planner,
    HedgedResolver hedgedResolver,
    IMediaDownloader downloader,
    IMediaValidator validator,
    ILibraryImporter importer,
    IAttemptRecorder recorder,
    IJobProgressTracker tracker,
    LookAheadCache lookAheadCache,
    LookAheadRunner lookAhead,
    SourceCacheStore sourceCache,
    RequestStatusUpdater statusUpdater,
    StagingArea staging,
    StreamChooser chooser,
    IServiceScopeFactory scopeFactory,
    IOptionsMonitor<SelectionOptions> selectionOptions,
    IOptionsMonitor<QueueOptions> queueOptions,
    IOptionsMonitor<DownloaderOptions> downloaderOptions,
    TimeProvider time,
    ILogger<JobProcessor> logger)
{
    private enum Delivery { Delivered, ProviderFailed, Rescheduled, AwaitingConfirmation }

    private sealed record Downloaded(DownloadResult Result, ResolvedStream Stream);

    private Task? _lookAheadTask;

    /// <param name="jobToken">Cancelled when the request is cancelled or the app stops.</param>
    /// <param name="shutdownToken">Cancelled when the app stops: the job goes back to Pending instead of Cancelled.</param>
    public async Task ProcessAsync(Guid jobId, CancellationToken jobToken, CancellationToken shutdownToken = default)
    {
        var job = await db.Jobs.Include(j => j.Request).FirstOrDefaultAsync(j => j.Id == jobId, jobToken).ConfigureAwait(false);
        if (job is null || job.Status != JobStatus.Pending)
            return;

        try
        {
            await RunAsync(job, jobToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (jobToken.IsCancellationRequested)
        {
            await MarkInterruptedAsync(job, shutdownToken.IsCancellationRequested).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            logger.LogInformation("Job {Job} was deleted while running", jobId);
            staging.Clean(jobId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Job {Job} crashed", jobId);
            await RescheduleAsync(job, $"internal error: {ex.Message}", keepStagedFile: false).ConfigureAwait(false);
        }
        finally
        {
            await WaitForLookAheadAsync().ConfigureAwait(false);
            tracker.Clear(jobId);
            await statusUpdater.UpdateAsync(job.RequestId).ConfigureAwait(false);
        }
    }

    private async Task RunAsync(DownloadJob job, CancellationToken ct)
    {
        if (job.Request.Status == RequestStatus.Cancelled)
        {
            job.Status = JobStatus.Cancelled;
            await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            return;
        }

        await MarkStartedAsync(job, ct).ConfigureAwait(false);
        if (await TryImportStagedFileAsync(job, ct).ConfigureAwait(false))
            return;

        var session = new ResolveSession(job.Id, job.ToMediaRef(), chooser.For(job.Request), lookAheadCache.Take(job.Id));
        var exclude = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (await planner.PlanAsync(job, exclude, ct).ConfigureAwait(false) is { Count: > 0 } plan)
        {
            await SetStatusAsync(job, JobStatus.Resolving, ct).ConfigureAwait(false);
            var candidate = await hedgedResolver.ResolveFirstUsableAsync(session, plan, exclude, ct).ConfigureAwait(false);
            if (candidate is null)
                break;

            if (await DeliverAsync(job, session, candidate, ct).ConfigureAwait(false) != Delivery.ProviderFailed)
                return;
            exclude.Add(candidate.Key);
        }

        await RescheduleAsync(job, session.LastError ?? "no enabled provider could deliver this media", keepStagedFile: false).ConfigureAwait(false);
    }

    /// <summary>Tries the provider's streams in order (a broken server often has a working sibling) before giving up on it.</summary>
    private async Task<Delivery> DeliverAsync(DownloadJob job, ResolveSession session, ResolvedCandidate candidate, CancellationToken ct)
    {
        foreach (var stream in StreamsToTry(candidate, session.Quality))
        {
            var delivery = await DeliverStreamAsync(job, session, candidate.Key, stream, ct).ConfigureAwait(false);
            if (delivery != Delivery.ProviderFailed)
                return delivery;
        }
        return Delivery.ProviderFailed;
    }

    private IEnumerable<ResolvedStream> StreamsToTry(ResolvedCandidate candidate, QualityRequirement quality)
    {
        return chooser.Order(candidate.Result.Streams, quality)
            .Where(s => !ReferenceEquals(s, candidate.Stream))
            .Prepend(candidate.Stream);
    }

    private async Task<Delivery> DeliverStreamAsync(DownloadJob job, ResolveSession session, string providerKey, ResolvedStream stream, CancellationToken ct)
    {
        var downloaded = await DownloadWithRecoveryAsync(job, session, providerKey, stream, ct).ConfigureAwait(false);
        if (downloaded is null)
            return Delivery.ProviderFailed;
        if (!downloaded.Result.Success)
            return Delivery.Rescheduled;

        var info = await ValidateAsync(job, session, providerKey, downloaded, ct).ConfigureAwait(false);
        if (info is null)
            return Delivery.ProviderFailed;

        await MarkReadyForImportAsync(job, downloaded, info, ct).ConfigureAwait(false);
        return await ImportAsync(job, providerKey, downloaded.Result.VideoPath!, downloaded.Result.Subtitles, info, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads one stream. A block without impersonation is retried once with TLS impersonation
    /// (yt-dlp native; not counted against the provider); an expired URL is re-resolved Selection:ReResolveOnExpiry
    /// times. Returns null when the provider failed, a failed result when the job was rescheduled for a local problem.
    /// </summary>
    private async Task<Downloaded?> DownloadWithRecoveryAsync(DownloadJob job, ResolveSession session, string providerKey, ResolvedStream stream, CancellationToken ct)
    {
        var reResolves = 0;
        var impersonationTried = false;
        while (true)
        {
            var result = await DownloadOnceAsync(job, providerKey, stream, ct).ConfigureAwait(false);
            var outcome = JobOutcomes.ForDownload(result);

            if (result.Failure == DownloadFailure.Blocked && !impersonationTried && ImpersonationFallback(stream) is { } impersonated)
            {
                impersonationTried = true;
                await RecordDownloadAsync(job, providerKey, stream, result, AttemptOutcome.LocalError, "blocked without TLS impersonation; retrying with --impersonate").ConfigureAwait(false);
                stream = impersonated;
                continue;
            }

            await RecordDownloadAsync(job, providerKey, stream, result, outcome).ConfigureAwait(false);
            if (result.Success)
                return new Downloaded(result, stream);

            staging.Clean(job.Id);
            if (outcome == AttemptOutcome.LocalError)
            {
                await RescheduleAsync(job, result.Detail ?? result.Failure.ToString(), keepStagedFile: false).ConfigureAwait(false);
                return new Downloaded(result, stream);
            }

            if (result.Failure == DownloadFailure.Expired && reResolves++ < selectionOptions.CurrentValue.ReResolveOnExpiry)
            {
                logger.LogInformation("Job {Job}: {Provider} stream expired, re-resolving", job.Id, providerKey);
                await SetStatusAsync(job, JobStatus.Resolving, ct).ConfigureAwait(false);
                if (await hedgedResolver.ResolveOneAsync(session, providerKey, ct).ConfigureAwait(false) is { } fresh)
                {
                    stream = SameServer(fresh.Result.Streams, stream) ?? fresh.Stream;
                    if (impersonationTried)
                        stream = ImpersonationFallback(stream) ?? stream;
                    continue;
                }
            }

            session.LastError = $"{providerKey}: download {result.Failure} – {result.Detail}";
            return null;
        }
    }

    /// <summary>After a re-resolve, the stream with the same label as the expired one (same server).</summary>
    private static ResolvedStream? SameServer(IReadOnlyList<ResolvedStream> streams, ResolvedStream expired) =>
        expired.Label is null ? null : streams.FirstOrDefault(s => s.Label == expired.Label);

    private ResolvedStream? ImpersonationFallback(ResolvedStream stream)
    {
        var target = downloaderOptions.CurrentValue.FallbackImpersonate;
        return stream.Impersonate is null && !string.IsNullOrWhiteSpace(target) ? stream with { Impersonate = target.Trim() } : null;
    }

    private async Task<DownloadResult> DownloadOnceAsync(DownloadJob job, string providerKey, ResolvedStream stream, CancellationToken ct)
    {
        job.Status = JobStatus.Downloading;
        job.ProviderKey = providerKey;
        job.Height = stream.Height;
        job.Progress = 0;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        StartLookAhead(job, providerKey, ct);
        staging.Clean(job.Id);
        var spec = new DownloadSpec(stream, staging.DirectoryFor(job.Id), StagingArea.FileNameFor(job.Id));
        var result = await downloader.DownloadAsync(spec, new JobProgressSink(job.Id, tracker, scopeFactory, time), ct).ConfigureAwait(false);
        if (result.Failure == DownloadFailure.Cancelled)
            ct.ThrowIfCancellationRequested();
        return result;
    }

    private Task RecordDownloadAsync(DownloadJob job, string providerKey, ResolvedStream stream, DownloadResult result, AttemptOutcome outcome, string? detail = null) =>
        recorder.RecordAsync(new ProviderAttempt
        {
            ProviderKey = providerKey,
            JobId = job.Id,
            Stage = AttemptStage.Download,
            Outcome = outcome,
            Height = stream.Height,
            DurationMs = (long)result.Duration.TotalMilliseconds,
            Progress = result.Progress,
            BytesPerSecond = result.Success && result.Bytes is > 0 && result.Duration > TimeSpan.Zero ? result.Bytes / result.Duration.TotalSeconds : null,
            Detail = detail is null ? result.Detail : $"{detail} ({result.Detail})",
            At = time.GetUtcNow(),
        });

    private async Task<MediaFileInfo?> ValidateAsync(DownloadJob job, ResolveSession session, string providerKey, Downloaded downloaded, CancellationToken ct)
    {
        var validation = CheckQuality(
            await validator.ValidateAsync(downloaded.Result.VideoPath!, ExpectedRuntimeOf(job), ct).ConfigureAwait(false),
            session.Quality);
        await recorder.RecordAsync(new ProviderAttempt
        {
            ProviderKey = providerKey,
            JobId = job.Id,
            Stage = AttemptStage.Validate,
            Outcome = validation.IsValid ? AttemptOutcome.Success : AttemptOutcome.Rejected,
            Height = validation.Info?.Height ?? downloaded.Stream.Height,
            Detail = validation.Reason,
            At = time.GetUtcNow(),
        }).ConfigureAwait(false);

        if (validation is { IsValid: true, Info: { } info })
            return info;
        staging.Clean(job.Id);
        session.LastError = $"{providerKey}: rejected – {validation.Reason}";
        return null;
    }

    /// <summary>Streams of unknown height are only measured after the download.</summary>
    private static ValidationResult CheckQuality(ValidationResult validation, QualityRequirement quality) =>
        validation is { IsValid: true, Info.Height: var height } && quality.Rejects(height)
            ? validation with { IsValid = false, Reason = $"{height}p is below the required {quality.MinHeight}p" }
            : validation;

    private async Task<Delivery> ImportAsync(DownloadJob job, string providerKey, string videoPath, IReadOnlyList<SubtitleFile> subtitles, MediaFileInfo info, CancellationToken ct)
    {
        var started = time.GetUtcNow();
        var result = await ImportOrFailAsync(new ImportItem(job.Request, job, videoPath, subtitles, info, providerKey), ct).ConfigureAwait(false);
        if (result.ExistingFile is { } existing)
        {
            await AwaitConfirmationAsync(job, existing).ConfigureAwait(false);
            return Delivery.AwaitingConfirmation;
        }

        var now = time.GetUtcNow();
        await recorder.RecordAsync(new ProviderAttempt
        {
            ProviderKey = providerKey,
            JobId = job.Id,
            Stage = AttemptStage.Import,
            Outcome = result.Success ? AttemptOutcome.Success : AttemptOutcome.ImportFailed,
            Height = info.Height,
            DurationMs = (long)(now - started).TotalMilliseconds,
            Detail = result.Detail,
            At = now,
        }).ConfigureAwait(false);

        if (!result.Success)
        {
            // Not the provider's fault: keep the validated file and retry only the import later.
            await RescheduleAsync(job, $"import failed: {result.Detail}", keepStagedFile: true).ConfigureAwait(false);
            return Delivery.Rescheduled;
        }

        await MarkCompletedAsync(job, providerKey, result.FinalPath ?? videoPath).ConfigureAwait(false);
        await sourceCache.UpsertAsync([new SourceCacheUpdate(providerKey, job.ToMediaRef(), Availability.Available, info.Height,
            subtitles.Select(s => s.Language).Distinct().ToList(), null, now)]).ConfigureAwait(false);
        staging.Clean(job.Id);
        logger.LogInformation("Job {Job} completed via {Provider}: {Path}", job.Id, providerKey, job.OutputPath);
        return Delivery.Delivered;
    }

    private async Task<ImportResult> ImportOrFailAsync(ImportItem item, CancellationToken ct)
    {
        try
        {
            return await importer.ImportAsync(item, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex.IsNotCancelledBy(ct))
        {
            logger.LogError(ex, "Import of job {Job} threw", item.Job.Id);
            return new ImportResult(false, null, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Import-only retry: a validated file from an earlier round is still staged.</summary>
    private async Task<bool> TryImportStagedFileAsync(DownloadJob job, CancellationToken ct)
    {
        if (job.OutputPath is not { } path || job.ProviderKey is not { } providerKey)
            return false;
        if (staging.Contains(job.Id, path) && File.Exists(path)
            && await validator.ValidateAsync(path, ExpectedRuntimeOf(job), ct).ConfigureAwait(false) is { IsValid: true, Info: { } info })
        {
            logger.LogInformation("Job {Job}: retrying the import of the staged file from {Provider}", job.Id, providerKey);
            await SetStatusAsync(job, JobStatus.Importing, ct).ConfigureAwait(false);
            await ImportAsync(job, providerKey, path, StagingArea.FindSubtitles(path), info, ct).ConfigureAwait(false);
            return true;
        }

        staging.Clean(job.Id);
        job.OutputPath = null;
        return false;
    }

    private void StartLookAhead(DownloadJob job, string providerKey, CancellationToken ct)
    {
        if (_lookAheadTask is null && lookAhead.AppliesTo(job))
            _lookAheadTask = Task.Run(() => lookAhead.RunAsync(job, providerKey, ct), CancellationToken.None);
    }

    /// <summary>Bounded by the resolve timeout; avoids the next job resolving the same episode concurrently.</summary>
    private async Task WaitForLookAheadAsync()
    {
        if (_lookAheadTask is null)
            return;
        try { await _lookAheadTask.WaitAsync(TimeSpan.FromSeconds(selectionOptions.CurrentValue.ResolveTimeoutSeconds + 5)).ConfigureAwait(false); }
        catch (TimeoutException) { }
    }

    // A movie job carries the movie's runtime; an episode without its own falls back to the show's typical one.
    private static ExpectedRuntime? ExpectedRuntimeOf(DownloadJob job) =>
        job.RuntimeMinutes is > 0 and var own ? new ExpectedRuntime(own, IsExact: true)
        : job.Request.RuntimeMinutes is > 0 and var typical ? new ExpectedRuntime(typical, IsExact: job.Request.Kind == MediaKind.Movie)
        : null;

    private async Task MarkStartedAsync(DownloadJob job, CancellationToken ct)
    {
        job.Status = JobStatus.Resolving;
        job.StartedAt ??= time.GetUtcNow();
        job.Progress = 0;
        if (job.Request.Status == RequestStatus.Pending)
            job.Request.Status = RequestStatus.Active;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private async Task SetStatusAsync(DownloadJob job, JobStatus status, CancellationToken ct)
    {
        if (job.Status == status)
            return;
        job.Status = status;
        job.Progress = status == JobStatus.Importing ? 1 : 0;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private async Task MarkReadyForImportAsync(DownloadJob job, Downloaded downloaded, MediaFileInfo info, CancellationToken ct)
    {
        job.Status = JobStatus.Importing;
        job.Progress = 1;
        job.Height = info.Height ?? downloaded.Stream.Height;
        job.DownloadDuration = downloaded.Result.Duration;
        job.SizeBytes = downloaded.Result.Bytes ?? info.SizeBytes;
        job.OutputPath = downloaded.Result.VideoPath;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private async Task MarkCompletedAsync(DownloadJob job, string providerKey, string finalPath)
    {
        job.Status = JobStatus.Completed;
        job.Progress = 1;
        job.ProviderKey = providerKey;
        job.OutputPath = finalPath;
        job.CompletedAt = time.GetUtcNow();
        job.LastError = null;
        job.NotBefore = null;
        job.Request.StickyProviderKey = providerKey;
        await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>The library already has this item: the staged file waits until the user replaces or keeps.</summary>
    private async Task AwaitConfirmationAsync(DownloadJob job, string existingFile)
    {
        job.Status = JobStatus.NeedsConfirmation;
        job.LastError = $"Already in the library: {existingFile}. Replace it with the download, or keep it.";
        logger.LogWarning("Job {Job} waits for confirmation: {File} already exists", job.Id, existingFile);
        await SaveIgnoringDeletionAsync().ConfigureAwait(false);
    }

    /// <summary>Attempts++ and back off Attempts × Queue:RetryDelayMinutes; Failed after Queue:MaxAttempts.</summary>
    private async Task RescheduleAsync(DownloadJob job, string error, bool keepStagedFile)
    {
        var q = queueOptions.CurrentValue;
        var now = time.GetUtcNow();
        job.Attempts++;
        job.LastError = error.Length > 1000 ? error[..1000] : error;
        job.Progress = 0;
        var failed = job.Attempts >= Math.Max(1, q.MaxAttempts);
        job.Status = failed ? JobStatus.Failed : JobStatus.Pending;
        job.CompletedAt = failed ? now : null;
        job.NotBefore = failed ? null : now.AddMinutes(job.Attempts * Math.Max(0, q.RetryDelayMinutes));
        if (failed || !keepStagedFile)
        {
            job.OutputPath = null;
            staging.Clean(job.Id);
        }

        logger.LogWarning("Job {Job} round {Attempt} failed ({Status}): {Error}", job.Id, job.Attempts, job.Status, job.LastError);
        await SaveIgnoringDeletionAsync().ConfigureAwait(false);
    }

    /// <summary>Shutdown: back to Pending (a file waiting for import is kept). Cancel: Cancelled, staging removed.</summary>
    private async Task MarkInterruptedAsync(DownloadJob job, bool shutdown)
    {
        var keepStaged = shutdown && job.Status == JobStatus.Importing && job.OutputPath is not null;
        job.Status = shutdown ? JobStatus.Pending : JobStatus.Cancelled;
        job.CompletedAt = shutdown ? null : time.GetUtcNow();
        job.Progress = 0;
        if (!keepStaged)
        {
            job.OutputPath = null;
            staging.Clean(job.Id);
        }
        await SaveIgnoringDeletionAsync().ConfigureAwait(false);
    }

    private async Task SaveIgnoringDeletionAsync()
    {
        try { await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (DbUpdateConcurrencyException) { logger.LogInformation("Job was deleted while running"); }
    }
}

public static class JobOutcomes
{
    public static AttemptOutcome ForDownload(DownloadResult result)
    {
        if (result.Success)
            return AttemptOutcome.Success;
        var partial = result.Progress > 0;
        return result.Failure switch
        {
            DownloadFailure.Expired => AttemptOutcome.Expired,
            DownloadFailure.Blocked => AttemptOutcome.Blocked,
            DownloadFailure.DiskFull => AttemptOutcome.LocalError,
            DownloadFailure.Cancelled => AttemptOutcome.Cancelled,
            DownloadFailure.ToolError when result.Detail?.StartsWith(Download.YtDlpDownloader.StartFailurePrefix, StringComparison.Ordinal) == true => AttemptOutcome.LocalError,
            DownloadFailure.Network => partial ? AttemptOutcome.PartialFailure : AttemptOutcome.Unreachable,
            _ => partial ? AttemptOutcome.PartialFailure : AttemptOutcome.Error,
        };
    }
}
