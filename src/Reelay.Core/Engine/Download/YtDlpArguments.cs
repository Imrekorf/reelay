using System.Globalization;
using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Engine.Download;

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

    public static List<string> Build(DownloadSpec spec, DownloaderOptions options)
    {
        var args = new List<string>();
        args.AddRange(OutputAndProgress(spec));
        args.AddRange(Transfer(options));
        args.AddRange(FormatAndContainer(spec, options));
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

    private static IEnumerable<string> Transfer(DownloaderOptions o)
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

        // ffmpeg as HLS downloader is sequential; it only remuxes afterwards.
        args.AddRange(["--downloader", "m3u8:native"]);
        if (FfmpegLocation(o.FfmpegPath) is { } ffmpeg)
            args.AddRange(["--ffmpeg-location", ffmpeg]);
        return args;
    }

    /// <summary>
    /// What to give --ffmpeg-location. yt-dlp wants a file or folder, not a command name: "ffmpeg" would be read as a
    /// folder that doesn't exist ("ffmpeg not found") even when it is on PATH. So a bare name is looked up on PATH
    /// here; when it isn't found nothing is passed and yt-dlp searches PATH itself.
    /// </summary>
    public static string? FfmpegLocation(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
            return null;
        var path = configured.Trim();
        if (path.Contains('/') || path.Contains('\\') || Path.IsPathRooted(path))
            return path;

        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in extensions.Prepend(""))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim().Trim('"'), path + ext);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch (ArgumentException)
                {
                    // A malformed PATH entry.
                }
            }
        }

        return null;
    }

    private static IEnumerable<string> FormatAndContainer(DownloadSpec spec, DownloaderOptions o)
    {
        var container = string.IsNullOrWhiteSpace(o.Container) ? "mkv" : o.Container.Trim().ToLowerInvariant();
        return
        [
            // yt-dlp merges before user postprocessors run, so a merged file would reach the MPEG-TS copy below.
            "--format", spec.Stream.DisguisedSegments ? "b" : BuildFormatSelector(o.PreferredAudioLanguages),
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

        if (spec.Stream.DisguisedSegments)
        {
            // The download is MPEG-TS with a PNG in front of every segment; read as MPEG-TS, ffmpeg skips the
            // images. User postprocessors run before the remux, so the remux gets a clean file.
            yield return "--use-postprocessor";
            yield return "FFmpegCopyStream";
            yield return "--postprocessor-args";
            yield return "CopyStream+ffmpeg_i:-f mpegts";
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
