using Reelay.Contracts;
using Reelay.Core.Entities;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Requests;

public static class RequestMapping
{
    public static MediaKindDto ToDto(this MediaKind kind) => kind == MediaKind.Movie ? MediaKindDto.Movie : MediaKindDto.Tv;
    public static MediaKind ToEntity(this MediaKindDto kind) => kind == MediaKindDto.Movie ? MediaKind.Movie : MediaKind.Tv;

    public static RequestStatusDto ToDto(this RequestStatus s) => Enum.Parse<RequestStatusDto>(s.ToString());
    public static RequestStatus ToEntity(this RequestStatusDto s) => Enum.Parse<RequestStatus>(s.ToString());
    public static JobStatusDto ToDto(this JobStatus s) => Enum.Parse<JobStatusDto>(s.ToString());
    public static RequestSourceDto ToDto(this RequestSource s) => Enum.Parse<RequestSourceDto>(s.ToString());

    public static bool IsActive(this JobStatus s) => s is JobStatus.Resolving or JobStatus.Downloading or JobStatus.Importing;

    public static RequestSummaryDto ToSummary(MediaRequest r)
    {
        var jobs = r.Jobs;
        var progress = jobs.Count == 0 ? 0 : jobs.Average(j => j.Status == JobStatus.Completed ? 1 : Math.Clamp(j.Progress, 0, 1));
        var current = jobs.Where(j => j.Status.IsActive()).OrderBy(j => j.SortOrder).FirstOrDefault()?.ProviderKey
                      ?? r.StickyProviderKey;
        return new RequestSummaryDto(
            r.Id, r.Kind.ToDto(), r.TmdbId, r.Title, r.Year, r.PosterUrl, r.Status.ToDto(),
            progress,
            jobs.Count,
            jobs.Count(j => j.Status == JobStatus.Completed),
            jobs.Count(j => j.Status == JobStatus.Failed),
            r.PreferredProviderKey,
            current,
            r.Source.ToDto(),
            r.RequestedBy,
            r.CreatedAt,
            r.CompletedAt,
            r.MinHeight);
    }

    public static JobDto ToDto(DownloadJob j, DownloadProgress? live)
    {
        var downloading = j.Status == JobStatus.Downloading && live is not null;
        return new JobDto(
            j.Id, j.Season, j.Episode, j.EpisodeTitle, j.Status.ToDto(),
            downloading ? Math.Clamp(live!.Fraction, 0, 1) : j.Progress,
            downloading ? live!.BytesPerSecond : null,
            downloading ? live!.Eta : null,
            j.ProviderKey, j.Attempts, j.Height, j.LastError,
            j.CreatedAt, j.StartedAt, j.CompletedAt, j.DownloadDuration, j.SizeBytes, j.OutputPath);
    }

    public static AttemptDto ToDto(ProviderAttempt a) =>
        new(a.Id, a.ProviderKey, a.Stage.ToString(), a.Outcome.ToString(), a.Height, a.DurationMs, a.Progress, a.Detail, a.At, a.JobId);
}
