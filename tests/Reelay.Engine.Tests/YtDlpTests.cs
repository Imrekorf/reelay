using Microsoft.Extensions.Logging.Abstractions;
using Reelay.Core.Engine.Download;
using Reelay.Core.Engine.Validation;
using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Engine.Tests;

public class YtDlpTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static DownloadSpec Spec(string? impersonate = null) => new(
        new ResolvedStream
        {
            Url = new Uri("https://cdn.example/hls/master.m3u8?sig=a b"),
            Headers = new Dictionary<string, string> { ["Referer"] = "https://player.example/", ["Origin"] = "https://player.example" },
            Impersonate = impersonate,
        },
        "/staging/abc", "abc");

    private static string ValueAfter(List<string> args, string flag, int occurrence = 0) =>
        args[args.Select((a, i) => (a, i)).Where(x => x.a == flag).ElementAt(occurrence).i + 1];

    [Fact]
    public void Native_arguments_force_parallel_hls_and_remux()
    {
        var o = new DownloaderOptions { ConcurrentFragments = 12, Retries = 4, FragmentRetries = 9, FfmpegPath = "/opt/ffmpeg", Container = "MKV", ExtraArguments = "--limit-rate \"5 M\"" };
        var args = YtDlpArguments.Build(Spec(), o, TransferMode.Native);

        Assert.Equal("m3u8:native", ValueAfter(args, "--downloader"));
        Assert.Single(args, "--downloader");
        Assert.Equal("12", ValueAfter(args, "--concurrent-fragments"));
        Assert.Equal("4", ValueAfter(args, "--retries"));
        Assert.Equal("9", ValueAfter(args, "--fragment-retries"));
        Assert.Equal("fragment:exp=1:30", ValueAfter(args, "--retry-sleep"));
        Assert.Contains("--abort-on-unavailable-fragments", args);
        Assert.Equal("/opt/ffmpeg", ValueAfter(args, "--ffmpeg-location"));
        Assert.Equal("mkv", ValueAfter(args, "--remux-video"));
        Assert.Equal("mkv", ValueAfter(args, "--merge-output-format"));
        Assert.Equal("Referer:https://player.example/", ValueAfter(args, "--add-header"));
        Assert.Equal("Origin:https://player.example", ValueAfter(args, "--add-header", 1));
        Assert.Equal(Path.Combine("/staging/abc", "abc.%(ext)s"), ValueAfter(args, "--output"));
        Assert.Equal("5 M", ValueAfter(args, "--limit-rate"));
        Assert.DoesNotContain("--impersonate", args);
        Assert.Equal(["--", "https://cdn.example/hls/master.m3u8?sig=a%20b"], args[^2..]);
    }

    [Fact]
    public void Only_the_streams_own_headers_are_sent()
    {
        var spec = Spec() with { Stream = Spec().Stream with { Headers = new Dictionary<string, string> { ["User-Agent"] = "okhttp/4.12.0" } } };
        var args = YtDlpArguments.Build(spec, new DownloaderOptions(), TransferMode.Aria2c);
        Assert.Equal("User-Agent:okhttp/4.12.0", ValueAfter(args, "--add-header"));
        Assert.Single(args, "--add-header");
        Assert.DoesNotContain(args, a => a.Contains("Referer", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Aria2c_arguments_use_aria2c_for_files_and_keep_hls_native()
    {
        var o = new DownloaderOptions { Aria2cPath = "/usr/bin/aria2c", Aria2cConnections = 8, Retries = 3, Aria2cArgs = "--lowest-speed-limit=50K" };
        var args = YtDlpArguments.Build(Spec(), o, TransferMode.Aria2c);

        Assert.Equal("/usr/bin/aria2c", ValueAfter(args, "--downloader"));
        Assert.Equal("m3u8:native", ValueAfter(args, "--downloader", 1));
        Assert.Equal(
            "aria2c:-x 8 -s 8 -j 8 -k 1M --file-allocation=none --summary-interval=1 --console-log-level=warn --max-tries=3 --retry-wait=2 --lowest-speed-limit=50K",
            ValueAfter(args, "--downloader-args"));
        Assert.Contains("--concurrent-fragments", args);
    }

    [Fact]
    public void Transfer_mode_falls_back_to_native_for_impersonation_missing_binary_or_empty_option()
    {
        var selector = new TransferModeSelector(NullLogger<TransferModeSelector>.Instance);
        var shell = OperatingSystem.IsWindows() ? "cmd" : "sh"; // exists on PATH
        Assert.Equal(TransferMode.Aria2c, selector.Select(Spec().Stream, new DownloaderOptions { Aria2cPath = shell }));
        Assert.Equal(TransferMode.Native, selector.Select(Spec("chrome").Stream, new DownloaderOptions { Aria2cPath = shell }));
        Assert.Equal(TransferMode.Native, selector.Select(Spec().Stream, new DownloaderOptions { Aria2cPath = "/nonexistent/aria2c" }));
        Assert.Equal(TransferMode.Native, selector.Select(Spec().Stream, new DownloaderOptions { ExternalDownloader = "" }));
        Assert.Equal(TransferMode.External, selector.Select(Spec().Stream, new DownloaderOptions { ExternalDownloader = "axel" }));

        var args = YtDlpArguments.Build(Spec("chrome"), new DownloaderOptions(), TransferMode.Native);
        Assert.Equal("chrome", ValueAfter(args, "--impersonate"));
    }

    [Fact]
    public void Format_selector_prefers_audio_languages_in_order()
    {
        Assert.Equal("bv*+ba[language^=en]/bv*+ba[language^=de]/bv*+ba/b", YtDlpArguments.BuildFormatSelector(["en", "ger"]));
        Assert.Equal("bv*+ba[language^=en]/bv*+ba[language^=nl]/bv*+ba/b", YtDlpArguments.BuildFormatSelector(["en,nl"]));
    }

    [Fact]
    public void Parses_native_hls_progress_from_real_output()
    {
        // Captured from yt-dlp 2026.11.23 against a local 15-fragment HLS stream.
        var p = new YtDlpProgressParser();
        Assert.Null(p.Parse("[reelay-formats] 0"));
        var first = p.Parse("[reelay] downloading|1024|NA|1528440.0|0|NA|0|15")!;
        Assert.Equal(0, first.Fraction);
        Assert.Equal(1528440, first.TotalBytes);
        var mid = p.Parse("[reelay] downloading|807648|NA|1868914.2857142857|3437265.779590168|NA|6|15")!;
        Assert.Equal(6 / 15d, mid.Fraction, 6);
        Assert.Equal(3437265.779590168, mid.BytesPerSecond!.Value, 3);
        var done = p.Parse("[reelay] finished|1518664|1518664|NA|7827856.87319703|NA|NA|NA")!;
        Assert.Equal(1, done.Fraction);
        Assert.Null(p.Parse("[reelay-file] /staging/abc/abc.mkv"));
        Assert.Equal("/staging/abc/abc.mkv", p.FinalPath);
    }

    [Fact]
    public void Two_part_selection_reports_overall_progress()
    {
        var p = new YtDlpProgressParser();
        p.Parse("[reelay-formats] 1080p+audio-en");
        Assert.Equal(0.25, p.Parse("[reelay] downloading|5|10|NA|1|3|NA|NA")!.Fraction, 6);
        Assert.Equal(0.5, p.Parse("[reelay] finished|10|10|NA|NA|NA|NA|NA")!.Fraction, 6);
        Assert.Equal(0.75, p.Parse("[reelay] downloading|5|10|NA|1|NA|NA|NA")!.Fraction, 6);
        Assert.Equal(TimeSpan.FromSeconds(3), new YtDlpProgressParser().Parse("[reelay] downloading|5|10|NA|1|3|NA|NA")!.Eta);
    }

    [Fact]
    public void Parses_aria2c_readout_passed_through_by_ytdlp()
    {
        // Captured from yt-dlp + aria2c 1.37.0 downloading a 20 MB MP4.
        var p = new YtDlpProgressParser();
        var a = p.Parse("[#1bf452 6.2MiB/19MiB(32%) CN:16 DL:3.0MiB ETA:4s]")!;
        Assert.Equal(0.32, a.Fraction, 6);
        Assert.Equal((long)(6.2 * 1024 * 1024), a.DownloadedBytes);
        Assert.Equal(19L * 1024 * 1024, a.TotalBytes);
        Assert.Equal(3.0 * 1024 * 1024, a.BytesPerSecond!.Value, 0);
        Assert.Equal(TimeSpan.FromSeconds(4), a.Eta);
        var b = p.Parse("[#ab9ab0 18MiB/19MiB(94%) CN:3 DL:4.5MiB]")!;
        Assert.Equal(0.94, b.Fraction, 6);
        Assert.Null(b.Eta);
        Assert.Equal(1, p.Parse("[reelay] finished|20523324|20523324|NA|4981534.749046472|NA|NA|NA")!.Fraction);
        Assert.Equal(TimeSpan.FromSeconds(90), YtDlpProgressParser.ParseEta("1m30s"));
        Assert.Null(p.Parse("FILE: /staging/abc/./abc.mp4.part"));
    }

    public static TheoryData<string[], double, DownloadFailure> RealFailures => new()
    {
        { ["ERROR: [generic] index: Unable to download webpage: HTTP Error 403: Forbidden (caused by <HTTPError 403: Forbidden>)"], 0, DownloadFailure.Blocked },
        { ["ERROR: [generic] index: Unable to download webpage: HTTP Error 410: Gone (caused by <HTTPError 410: Gone>)"], 0, DownloadFailure.Expired },
        { ["ERROR: [generic] index: Unable to download webpage: HTTP Error 404: Not Found (caused by <HTTPError 404: Not Found>)"], 0, DownloadFailure.NotFound },
        { ["ERROR: [generic] index: Unable to download webpage: HTTP Error 500: Internal Server Error (caused by <HTTPError 500: Internal Server Error>)"], 0, DownloadFailure.Network },
        { ["ERROR: [generic] x: Unable to download webpage: HTTPConnection(host='nonexistent.invalid', port=80): Failed to resolve 'nonexistent.invalid' ([Errno -2] Name or service not known)"], 0, DownloadFailure.Network },
        // fragments refused mid-download: the signed URL expired
        { ["ERROR: [download] Got error: HTTP Error 403: Forbidden. Giving up after 1 retries", "ERROR: fragment 7 not found, unable to continue"], 0.4, DownloadFailure.Expired },
        { ["ERROR: Unable to download video: [Errno 28] No space left on device"], 0.5, DownloadFailure.DiskFull },
        // aria2c reports on stdout, yt-dlp only its exit code on stderr
        { ["  -> [HttpSkipResponseCommand.cc:240] errorCode=22 The response status is not successful. status=403", "ERROR: aria2c exited with code 22"], 0, DownloadFailure.Blocked },
        { ["ERROR: aria2c exited with code 3"], 0, DownloadFailure.NotFound },
        { ["ERROR: aria2c exited with code 9"], 0.2, DownloadFailure.DiskFull },
        { ["ERROR: Postprocessing: Conversion failed!"], 1, DownloadFailure.ToolError },
    };

    [Theory]
    [MemberData(nameof(RealFailures))]
    public void Classifies_real_failures(string[] lines, double progress, DownloadFailure expected)
    {
        var (failure, detail) = YtDlpFailureClassifier.Classify(lines, progress, null, Now);
        Assert.Equal(expected, failure);
        Assert.False(string.IsNullOrWhiteSpace(detail));
    }

    [Fact]
    public void Refused_url_past_its_expiry_counts_as_expired()
    {
        string[] lines = ["ERROR: [generic] index: Unable to download webpage: HTTP Error 403: Forbidden"];
        Assert.Equal(DownloadFailure.Expired, YtDlpFailureClassifier.Classify(lines, 0, Now.AddMinutes(-1), Now).Failure);
    }

    [Fact]
    public void Aria2c_error_lines_are_kept_as_diagnostics()
    {
        Assert.True(YtDlpFailureClassifier.IsDiagnostic("Exception: [AbstractCommand.cc:351] errorCode=22 URI=http://127.0.0.1/once/movie.mp4"));
        Assert.False(YtDlpFailureClassifier.IsDiagnostic("[download] Destination: /staging/abc.mp4"));
    }

    [Fact]
    public void Validator_reads_real_ffprobe_json_and_applies_rules()
    {
        const string json = """
            {"streams":[{"index":0,"codec_name":"h264","codec_type":"video","width":1280,"height":720,"disposition":{"attached_pic":0},"tags":{}},
                        {"index":1,"codec_name":"aac","codec_type":"audio","disposition":{"attached_pic":0},"tags":{"language":"eng"}}],
             "format":{"format_name":"matroska,webm","duration":"30.023390","size":"1395663"}}
            """;
        var info = FfprobeValidator.Parse(json, 1395663);
        Assert.Equal(720, info.Height);
        Assert.Equal("h264", info.VideoCodec);
        Assert.Equal(["en"], info.AudioLanguages);
        Assert.Equal(30.02339, info.Duration.TotalSeconds, 4);

        var o = new ValidationOptions { MinRuntimeRatio = 0.5 };
        Assert.True(FfprobeValidator.Evaluate(info, 1, o).IsValid);
        Assert.Contains("too short", FfprobeValidator.Evaluate(info, 2, o).Reason);
        Assert.Equal("no audio stream", FfprobeValidator.Evaluate(info with { AudioCodec = null }, null, o).Reason);
        Assert.True(FfprobeValidator.Evaluate(info with { AudioCodec = null }, null, new ValidationOptions { RequireAudio = false }).IsValid);
    }
}
