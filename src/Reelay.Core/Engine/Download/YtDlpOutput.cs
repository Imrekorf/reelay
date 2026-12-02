using System.Globalization;
using System.Text.RegularExpressions;
using Reelay.Core.Services;

namespace Reelay.Core.Engine.Download;

/// <summary>
/// Parses yt-dlp stdout produced with <see cref="YtDlpArguments"/>: our progress template, aria2c's console
/// readout (yt-dlp passes aria2c's stdout through and only reports "finished" itself), the selected format
/// (a "video+audio" selection downloads two parts) and the final path. One instance per run.
/// </summary>
public sealed partial class YtDlpProgressParser
{
    // [#1bf452 6.2MiB/19MiB(32%) CN:16 DL:3.0MiB ETA:4s]
    [GeneratedRegex(@"^\[#\w+ (?<done>[\d.]+[KMGT]?i?B)/(?<total>[\d.]+[KMGT]?i?B)\((?<pct>\d+)%\)(?: CN:\d+)?(?: DL:(?<speed>[\d.]+[KMGT]?i?B))?(?: ETA:(?<eta>[\dhms]+))?\]")]
    private static partial Regex Aria2cReadout();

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
        if (TryStrip(line, YtDlpArguments.ProgressPrefix, out var template))
            return ParseTemplate(template);
        var readout = Aria2cReadout().Match(line.Trim());
        return readout.Success ? ParseAria2c(readout) : null;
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

    private DownloadProgress ParseAria2c(Match m) =>
        Report(
            int.Parse(m.Groups["pct"].Value, CultureInfo.InvariantCulture) / 100d,
            ParseSize(m.Groups["done"].Value),
            ParseSize(m.Groups["total"].Value),
            m.Groups["speed"].Success ? ParseSize(m.Groups["speed"].Value) : null,
            m.Groups["eta"].Success ? ParseEta(m.Groups["eta"].Value) : null);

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

    /// <summary>aria2c sizes: "336KiB", "1.4MiB", "19MiB", "512B".</summary>
    public static long? ParseSize(string s)
    {
        var unitStart = s.IndexOfAny(['K', 'M', 'G', 'T', 'B']);
        if (unitStart <= 0 || ParseDouble(s[..unitStart]) is not { } number)
            return null;
        var exponent = s[unitStart] switch { 'K' => 1, 'M' => 2, 'G' => 3, 'T' => 4, _ => 0 };
        return (long)(number * Math.Pow(1024, exponent));
    }

    /// <summary>aria2c ETA: "4s", "1m30s", "2h5m".</summary>
    public static TimeSpan? ParseEta(string s)
    {
        var total = TimeSpan.Zero;
        foreach (Match part in Regex.Matches(s, @"(\d+)([hms])"))
        {
            var n = int.Parse(part.Groups[1].Value, CultureInfo.InvariantCulture);
            total += part.Groups[2].Value switch { "h" => TimeSpan.FromHours(n), "m" => TimeSpan.FromMinutes(n), _ => TimeSpan.FromSeconds(n) };
        }
        return total;
    }
}

/// <summary>Maps a failed run's diagnostics (yt-dlp stderr + aria2c errors from stdout) to a <see cref="DownloadFailure"/>.</summary>
public static partial class YtDlpFailureClassifier
{
    [GeneratedRegex(@"(?:HTTP Error |status=)(\d{3})")]
    private static partial Regex HttpStatus();

    [GeneratedRegex(@"aria2c exited with code (\d+)")]
    private static partial Regex Aria2cExitCode();

    private static readonly string[] NetworkMarkers =
    [
        "Failed to resolve", "Name or service not known", "Temporary failure in name resolution", "timed out",
        "Connection refused", "Connection reset", "Connection aborted", "IncompleteRead", "Remote end closed",
        "Network is unreachable", "EOF occurred", "Unable to download webpage",
    ];

    /// <summary>Lines worth keeping from stdout for classification (aria2c reports its errors there).</summary>
    public static bool IsDiagnostic(string stdoutLine) =>
        stdoutLine.Contains("errorCode=", StringComparison.Ordinal) || stdoutLine.Contains("ERROR", StringComparison.Ordinal);

    public static (DownloadFailure Failure, string Detail) Classify(
        IReadOnlyList<string> diagnostics, double progress, DateTimeOffset? expiresAt, DateTimeOffset now)
    {
        var detail = Summarize(diagnostics);
        if (diagnostics.Any(l => l.Contains("No space left on device", StringComparison.OrdinalIgnoreCase) || l.Contains("[Errno 28]", StringComparison.Ordinal)))
            return (DownloadFailure.DiskFull, detail);

        var aria2cStatus = StatusFromAria2cExitCode(diagnostics, out var aria2cFailure);
        var status = LastHttpStatus(diagnostics) ?? aria2cStatus;
        if (status is null && aria2cFailure is { } failure)
            return (failure, detail);

        return status switch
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

    /// <summary>aria2c exit codes: 3 not found, 9 disk full, 2/6/19 network, 24 auth.</summary>
    private static int? StatusFromAria2cExitCode(IReadOnlyList<string> lines, out DownloadFailure? failure)
    {
        failure = null;
        var match = lines.Select(l => Aria2cExitCode().Match(l)).LastOrDefault(m => m.Success);
        if (match is null)
            return null;
        switch (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture))
        {
            case 3: return 404;
            case 24: return 401;
            case 9: failure = DownloadFailure.DiskFull; return null;
            case 2 or 6 or 19: failure = DownloadFailure.Network; return null;
            default: return null;
        }
    }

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
