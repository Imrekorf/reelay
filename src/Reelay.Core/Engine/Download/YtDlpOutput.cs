using System.Globalization;
using System.Text.RegularExpressions;
using Reelay.Core.Infrastructure;
using Reelay.Core.Services;

namespace Reelay.Core.Engine.Download;

/// <summary>
/// Parses yt-dlp stdout produced with <see cref="YtDlpArguments"/>: our progress template, the selected format
/// (a "video+audio" selection downloads two parts) and the final path. One instance per run.
/// </summary>
public sealed partial class YtDlpProgressParser
{
    private int _parts = 1;
    private int _finishedParts;

    public string? FinalPath { get; private set; }

    /// <summary>Overall fraction, monotonic, 0..1.</summary>
    public double Fraction { get; private set; }

    /// <summary>Returns progress when the line was a progress line.</summary>
    public DownloadProgress? Parse(string line)
    {
        if (TryStrip(line, YtDlpArguments.FilePrefix, out var path))
        {
            FinalPath = path;
            return null;
        }
        if (TryStrip(line, YtDlpArguments.FormatsPrefix, out var formatId))
        {
            _parts = formatId.Count(c => c == '+') + 1;
            return null;
        }
        return TryStrip(line, YtDlpArguments.ProgressPrefix, out var template) ? ParseTemplate(template) : null;
    }

    private DownloadProgress? ParseTemplate(string value)
    {
        var f = value.Split('|');
        if (f.Length < 8)
            return null;

        var finished = f[0] == "finished";
        var downloaded = ParseLong(f[1]);
        var total = ParseLong(f[2]) ?? ParseLong(f[3]);
        var fragmentIndex = ParseLong(f[6]);
        var fragmentCount = ParseLong(f[7]);

        var partFraction = finished ? 1
            : fragmentCount is > 0 && fragmentIndex is not null ? (double)fragmentIndex.Value / fragmentCount.Value
            : total is > 0 && downloaded is not null ? (double)downloaded.Value / total.Value
            : 0;

        var eta = ParseDouble(f[5]) is { } seconds and >= 0 ? TimeSpan.FromSeconds(seconds) : (TimeSpan?)null;
        var progress = Report(partFraction, downloaded, total, ParseDouble(f[4]), eta);
        if (finished)
            _finishedParts++;
        return progress;
    }

    private DownloadProgress Report(double partFraction, long? downloaded, long? total, double? speed, TimeSpan? eta)
    {
        var overall = (Math.Min(_finishedParts, _parts - 1) + Math.Clamp(partFraction, 0, 1)) / _parts;
        Fraction = Math.Max(Fraction, Math.Clamp(overall, 0, 1));
        return new DownloadProgress(Fraction, downloaded, total, speed, eta);
    }

    private static bool TryStrip(string line, string prefix, out string rest)
    {
        rest = line.StartsWith(prefix, StringComparison.Ordinal) ? line[prefix.Length..].Trim() : string.Empty;
        return rest.Length > 0;
    }

    private static long? ParseLong(string s) => ParseDouble(s) is { } d ? (long)d : null;

    private static double? ParseDouble(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && !double.IsNaN(d) ? d : null;
}

/// <summary>Maps a failed run's diagnostics (yt-dlp stderr) to a <see cref="DownloadFailure"/>.</summary>
public static partial class YtDlpFailureClassifier
{
    [GeneratedRegex(@"(?:HTTP Error |status=)(\d{3})")]
    private static partial Regex HttpStatus();

    private static readonly string[] NetworkMarkers =
    [
        "Failed to resolve", "Name or service not known", "Temporary failure in name resolution", "timed out",
        "Connection refused", "Connection reset", "Connection aborted", "IncompleteRead", "Remote end closed",
        "Network is unreachable", "EOF occurred", "Unable to download webpage",
    ];

    public static (DownloadFailure Failure, string Detail) Classify(
        IReadOnlyList<string> diagnostics, double progress, DateTimeOffset? expiresAt, DateTimeOffset now)
    {
        var detail = Summarize(diagnostics);
        // Our side, not the provider's: the job is rescheduled instead of trying every other source (same path as a missing yt-dlp).
        if (diagnostics.Any(l => l.Contains("ffmpeg not found", StringComparison.OrdinalIgnoreCase)
                                 || l.Contains("ffprobe and ffmpeg not found", StringComparison.OrdinalIgnoreCase)))
            return (DownloadFailure.ToolError,
                $"{ProcessRunner.StartFailurePrefix} ffmpeg: yt-dlp cannot find it (check Downloader:FfmpegPath). {detail}");
        if (diagnostics.Any(l => l.Contains("No space left on device", StringComparison.OrdinalIgnoreCase) || l.Contains("[Errno 28]", StringComparison.Ordinal)))
            return (DownloadFailure.DiskFull, detail);

        return LastHttpStatus(diagnostics) switch
        {
            410 => (DownloadFailure.Expired, detail),
            // A URL that worked and then stopped (or is past its signed expiry) has expired; one refused from the start is blocked.
            403 => (progress > 0 || expiresAt <= now ? DownloadFailure.Expired : DownloadFailure.Blocked, detail),
            401 or 429 or 451 => (DownloadFailure.Blocked, detail),
            404 => (DownloadFailure.NotFound, detail),
            >= 500 => (DownloadFailure.Network, detail),
            _ when diagnostics.Any(l => NetworkMarkers.Any(m => l.Contains(m, StringComparison.OrdinalIgnoreCase))) => (DownloadFailure.Network, detail),
            _ => (DownloadFailure.ToolError, detail),
        };
    }

    private static int? LastHttpStatus(IReadOnlyList<string> lines) =>
        lines.SelectMany(l => HttpStatus().Matches(l)).Select(m => (int?)int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).LastOrDefault();

    private static string Summarize(IReadOnlyList<string> lines)
    {
        var detail = (lines.LastOrDefault(l => l.StartsWith("ERROR:", StringComparison.Ordinal))
                      ?? lines.LastOrDefault(l => !string.IsNullOrWhiteSpace(l))
                      ?? "yt-dlp failed without output").Trim();
        var status = lines.LastOrDefault(l => HttpStatus().IsMatch(l))?.Trim();
        if (status is not null && !detail.Contains(status, StringComparison.Ordinal))
            detail = $"{detail} ({status})";
        return detail.Length > 400 ? detail[..400] : detail;
    }
}
