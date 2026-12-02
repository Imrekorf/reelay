using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Core.Infrastructure;
using Reelay.Core.Options;
using Reelay.Core.Services;

namespace Reelay.Core.Engine.Download;

/// <summary><see cref="IMediaDownloader"/> running yt-dlp as a child process, plus provider subtitles.</summary>
public sealed class YtDlpDownloader(
    IOptionsMonitor<DownloaderOptions> options,
    TransferModeSelector modeSelector,
    SubtitleFetcher subtitles,
    TimeProvider time,
    ILogger<YtDlpDownloader> logger) : IMediaDownloader
{
    /// <summary>Detail prefix of failures caused by a missing/unstartable tool (not the provider's fault).</summary>
    public const string StartFailurePrefix = ProcessRunner.StartFailurePrefix;

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".webm", ".ts", ".m4v", ".mov",
    };

    public async Task<DownloadResult> DownloadAsync(DownloadSpec spec, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
    {
        var o = options.CurrentValue;
        var stopwatch = Stopwatch.StartNew();
        Directory.CreateDirectory(spec.OutputDirectory);
        if (!HasFreeSpace(spec.OutputDirectory, o.MinimumFreeSpaceGb, out var spaceDetail))
            return Fail(DownloadFailure.DiskFull, 0, stopwatch.Elapsed, spaceDetail);

        var mode = modeSelector.Select(spec.Stream, o);
        logger.LogInformation("yt-dlp ({Mode}) {Url} → {Dir}", mode, spec.Stream.Url.GetLeftPart(UriPartial.Path), spec.OutputDirectory);

        var parser = new YtDlpProgressParser();
        var diagnostics = new BoundedLines(200);
        ProcessRunResult run;
        try
        {
            run = await ProcessRunner.RunAsync(
                o.YtDlpPath,
                YtDlpArguments.Build(spec, o, mode),
                line =>
                {
                    if (parser.Parse(line) is { } p)
                        progress?.Report(p);
                    else if (YtDlpFailureClassifier.IsDiagnostic(line))
                        diagnostics.Add(line);
                },
                diagnostics.Add,
                TimeSpan.FromMinutes(Math.Max(1, o.TimeoutMinutes)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            DeleteOutputs(spec);
            return Fail(DownloadFailure.Cancelled, parser.Fraction, stopwatch.Elapsed, "cancelled");
        }

        var failure = InterpretFailure(run, spec, parser, diagnostics.Snapshot(), o);
        if (failure is { } f)
        {
            DeleteOutputs(spec);
            logger.LogWarning("yt-dlp failed ({Failure}): {Detail}", f.Failure, f.Detail);
            return Fail(f.Failure, parser.Fraction, stopwatch.Elapsed, f.Detail);
        }

        var video = parser.FinalPath is { } finalPath && File.Exists(finalPath) ? finalPath : FindVideo(spec);
        if (video is null)
            return Fail(DownloadFailure.ToolError, parser.Fraction, stopwatch.Elapsed, "yt-dlp exited 0 but no output file was found");

        var downloadDuration = stopwatch.Elapsed;
        var bytes = new FileInfo(video).Length;
        progress?.Report(new DownloadProgress(1, bytes, bytes, null, TimeSpan.Zero));

        var subs = await FetchSubtitlesAsync(spec, cancellationToken).ConfigureAwait(false);
        return new DownloadResult(true, video, subs, DownloadFailure.None, 1, bytes, downloadDuration, null);
    }

    private (DownloadFailure Failure, string Detail)? InterpretFailure(ProcessRunResult run, DownloadSpec spec, YtDlpProgressParser parser, IReadOnlyList<string> diagnostics, DownloaderOptions o)
    {
        if (run.StartError is not null)
            return (DownloadFailure.ToolError, run.StartError);
        if (run.TimedOut)
            return (DownloadFailure.Network, $"timed out after {o.TimeoutMinutes} min");
        if (run.ExitCode != 0)
            return YtDlpFailureClassifier.Classify(diagnostics, parser.Fraction, spec.Stream.ExpiresAt, time.GetUtcNow());
        return null;
    }

    private async Task<IReadOnlyList<SubtitleFile>> FetchSubtitlesAsync(DownloadSpec spec, CancellationToken cancellationToken)
    {
        try
        {
            return await subtitles.FetchAsync(spec, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Subtitle download failed; continuing without provider subtitles");
            return [];
        }
    }

    private static DownloadResult Fail(DownloadFailure failure, double progress, TimeSpan duration, string detail) =>
        new(false, null, [], failure, progress, null, duration, detail);

    internal static bool HasFreeSpace(string directory, double minimumGb, out string detail)
    {
        detail = string.Empty;
        if (minimumGb <= 0)
            return true;
        try
        {
            var free = new DriveInfo(Path.GetFullPath(directory)).AvailableFreeSpace;
            if (free >= (long)(minimumGb * 1024 * 1024 * 1024))
                return true;
            detail = $"only {free / 1024d / 1024 / 1024:0.0} GB free on the staging volume, {minimumGb:0.#} GB required";
            return false;
        }
        catch (Exception)
        {
            return true; // unknown volume: let the download try
        }
    }

    private static string? FindVideo(DownloadSpec spec) =>
        Directory.EnumerateFiles(spec.OutputDirectory, spec.FileNameWithoutExtension + ".*")
            .Where(f => VideoExtensions.Contains(Path.GetExtension(f)))
            .OrderByDescending(f => new FileInfo(f).Length)
            .FirstOrDefault();

    private static void DeleteOutputs(DownloadSpec spec)
    {
        if (!Directory.Exists(spec.OutputDirectory))
            return;
        foreach (var file in Directory.EnumerateFiles(spec.OutputDirectory, spec.FileNameWithoutExtension + "*"))
        {
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed class BoundedLines(int capacity)
    {
        private readonly Queue<string> _lines = new();

        public void Add(string line)
        {
            lock (_lines)
            {
                _lines.Enqueue(line);
                if (_lines.Count > capacity)
                    _lines.Dequeue();
            }
        }

        public IReadOnlyList<string> Snapshot()
        {
            lock (_lines)
                return [.. _lines];
        }
    }
}
