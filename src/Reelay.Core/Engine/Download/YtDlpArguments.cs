using System.Globalization;
using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Engine.Download;

/// <summary>
/// How yt-dlp transfers the media. HLS is always fragment-parallel through yt-dlp's native downloader:
/// yt-dlp (2026.11) no longer delegates HLS fragments to aria2c (Aria2cFD supports http/https/ftp only).
/// </summary>
public enum TransferMode
{
    Native,

    /// <summary>aria2c for plain files (multi-connection), native for HLS.</summary>
    Aria2c,

    /// <summary>Another yt-dlp external downloader named in Downloader:ExternalDownloader.</summary>
    External,
}

/// <summary>Builds the yt-dlp argument list (every element is one argv entry; no shell).</summary>
public static class YtDlpArguments
{
    public const string ProgressPrefix = "[reelay] ";
    public const string FormatsPrefix = "[reelay-formats] ";
    public const string FilePrefix = "[reelay-file] ";

    /// <summary>status|downloaded|total|estimate|speed|eta|fragment index|fragment count; missing values print "NA".</summary>
    public const string ProgressTemplate =
        "download:" + ProgressPrefix +
        "%(progress.status)s|%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)s|" +
        "%(progress.speed)s|%(progress.eta)s|%(progress.fragment_index)s|%(progress.fragment_count)s";

    public static List<string> Build(DownloadSpec spec, DownloaderOptions options, TransferMode mode)
    {
        var args = new List<string>();
        args.AddRange(OutputAndProgress(spec));
        args.AddRange(Transfer(options, mode));
        args.AddRange(FormatAndContainer(options));
        args.AddRange(StreamSpecific(spec));
        args.AddRange(SplitExtra(options.ExtraArguments));
        args.Add("--");
        args.Add(spec.Stream.Url.AbsoluteUri);
        return args;
    }

    private static IEnumerable<string> OutputAndProgress(DownloadSpec spec) =>
    [
        "--ignore-config",
        "--no-cache-dir",
        "--color", "never",
        "--no-playlist",
        // A stream URL, never a site page: no site extractor may claim the CDN host.
        "--force-generic-extractor",
        "--newline",
        "--progress",
        "--progress-delta", "1",
        "--progress-template", ProgressTemplate,
        // --print implies --simulate and --quiet.
        "--no-simulate",
        "--print", "before_dl:" + FormatsPrefix + "%(format_id)s",
        "--print", "after_move:" + FilePrefix + "%(filepath)s",
        "--no-mtime",
        "--output", Path.Combine(spec.OutputDirectory, spec.FileNameWithoutExtension + ".%(ext)s"),
    ];

    private static IEnumerable<string> Transfer(DownloaderOptions o, TransferMode mode)
    {
        var args = new List<string>
        {
            // yt-dlp's default skips missing fragments, silently truncating the file.
            "--abort-on-unavailable-fragments",
            "--concurrent-fragments", Invariant(Math.Max(1, o.ConcurrentFragments)),
            "--retries", Invariant(Math.Max(0, o.Retries)),
            "--fragment-retries", Invariant(Math.Max(0, o.FragmentRetries)),
            "--retry-sleep", "fragment:exp=1:30",
        };

        switch (mode)
        {
            case TransferMode.Aria2c:
                args.AddRange(["--downloader", o.Aria2cPath, "--downloader-args", "aria2c:" + Aria2cArguments(o)]);
                break;
            case TransferMode.External:
                args.AddRange(["--downloader", o.ExternalDownloader!.Trim()]);
                break;
        }

        // ffmpeg as HLS downloader is sequential; it only remuxes afterwards.
        args.AddRange(["--downloader", "m3u8:native"]);
        if (!string.IsNullOrWhiteSpace(o.FfmpegPath))
            args.AddRange(["--ffmpeg-location", o.FfmpegPath]);
        return args;
    }

    /// <summary>yt-dlp already forwards the stream headers to aria2c as --header.</summary>
    public static string Aria2cArguments(DownloaderOptions o)
    {
        var connections = Invariant(Math.Clamp(o.Aria2cConnections, 1, 16));
        var args = $"-x {connections} -s {connections} -j {connections} -k 1M --file-allocation=none " +
                   $"--summary-interval=1 --console-log-level=warn --max-tries={Invariant(Math.Max(1, o.Retries))} --retry-wait=2";
        return string.IsNullOrWhiteSpace(o.Aria2cArgs) ? args : $"{args} {o.Aria2cArgs.Trim()}";
    }

    private static IEnumerable<string> FormatAndContainer(DownloaderOptions o)
    {
        var container = string.IsNullOrWhiteSpace(o.Container) ? "mkv" : o.Container.Trim().ToLowerInvariant();
        return
        [
            "--format", BuildFormatSelector(o.PreferredAudioLanguages),
            "--merge-output-format", container,
            "--remux-video", container,
        ];
    }

    private static IEnumerable<string> StreamSpecific(DownloadSpec spec)
    {
        if (!string.IsNullOrWhiteSpace(spec.Stream.Impersonate))
        {
            yield return "--impersonate";
            yield return spec.Stream.Impersonate.Trim();
        }

        foreach (var (name, value) in spec.Stream.Headers)
        {
            if (string.IsNullOrWhiteSpace(name) || value is null)
                continue;
            yield return "--add-header";
            yield return $"{name.Trim()}:{value.Trim()}";
        }
    }

    /// <summary>Best video + best audio in the preferred languages (in order), any best audio, then best muxed.</summary>
    public static string BuildFormatSelector(IEnumerable<string>? preferredAudioLanguages)
    {
        var parts = LanguageCodes.NormalizeList(preferredAudioLanguages)
            .Where(l => l.All(char.IsAsciiLetterLower))
            .Select(l => $"bv*+ba[language^={l}]")
            .ToList();
        parts.Add("bv*+ba");
        parts.Add("b");
        return string.Join('/', parts);
    }

    /// <summary>Space separated with simple double-quote grouping.</summary>
    public static IEnumerable<string> SplitExtra(string? extra)
    {
        if (string.IsNullOrWhiteSpace(extra))
            yield break;
        var current = new System.Text.StringBuilder();
        var quoted = false;
        var has = false;
        foreach (var c in extra)
        {
            if (c == '"') { quoted = !quoted; has = true; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (has) { yield return current.ToString(); current.Clear(); has = false; }
                continue;
            }
            current.Append(c);
            has = true;
        }
        if (has)
            yield return current.ToString();
    }

    private static string Invariant(int value) => value.ToString(CultureInfo.InvariantCulture);
}
