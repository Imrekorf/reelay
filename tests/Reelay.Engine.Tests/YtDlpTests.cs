using Reelay.Core.Engine.Download;
using Reelay.Core.Engine.Queue;
using Reelay.Core.Entities;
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
        var args = YtDlpArguments.Build(Spec(), o);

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
        var args = YtDlpArguments.Build(spec, new DownloaderOptions());
        Assert.Equal("User-Agent:okhttp/4.12.0", ValueAfter(args, "--add-header"));
        Assert.Single(args, "--add-header");
        Assert.DoesNotContain(args, a => a.Contains("Referer", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Impersonation_is_passed_to_ytdlp()
    {
        var args = YtDlpArguments.Build(Spec("chrome"), new DownloaderOptions());
        Assert.Equal("chrome", ValueAfter(args, "--impersonate"));
    }

    [Fact]
    public void Disguised_segments_are_copied_as_mpegts_before_the_remux()
    {
        var spec = Spec() with { Stream = Spec().Stream with { DisguisedSegments = true } };
        var args = YtDlpArguments.Build(spec, new DownloaderOptions());

        Assert.Equal("FFmpegCopyStream", ValueAfter(args, "--use-postprocessor"));
        Assert.Equal("CopyStream+ffmpeg_i:-f mpegts", ValueAfter(args, "--postprocessor-args"));
        Assert.Equal("b", ValueAfter(args, "--format"));
        Assert.DoesNotContain("--use-postprocessor", YtDlpArguments.Build(Spec(), new DownloaderOptions()));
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
    public void Missing_ffmpeg_is_a_local_problem_not_the_providers()
    {
        string[] lines = ["ERROR: Postprocessing: ffmpeg not found. Please install or provide the path using --ffmpeg-location"];
        var (failure, detail) = YtDlpFailureClassifier.Classify(lines, 0, null, Now);

        Assert.Equal(DownloadFailure.ToolError, failure);
        Assert.Equal(AttemptOutcome.LocalError, JobOutcomes.ForDownload(new DownloadResult(false, null, [], failure, 0, null, TimeSpan.Zero, detail)));
    }

    [Fact]
    public void Ffmpeg_location_is_a_real_path_never_a_bare_command_name()
    {
        Assert.Equal("/opt/ffmpeg", YtDlpArguments.FfmpegLocation("/opt/ffmpeg"));
        Assert.Null(YtDlpArguments.FfmpegLocation(" "));
        // Not on PATH: nothing is passed (a bare name would be read by yt-dlp as a folder).
        Assert.Null(YtDlpArguments.FfmpegLocation("definitely-not-installed-ffmpeg"));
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

        var o = new ValidationOptions { MinRuntimeToleranceMinutes = 0 };
        Assert.True(FfprobeValidator.Evaluate(info, null, o).IsValid);
        Assert.Contains("too short", FfprobeValidator.Evaluate(info, new ExpectedRuntime(2, IsExact: true), o).Reason);
        Assert.Equal("no audio stream", FfprobeValidator.Evaluate(info with { AudioCodec = null }, null, o).Reason);
        Assert.True(FfprobeValidator.Evaluate(info with { AudioCodec = null }, null, new ValidationOptions { RequireAudio = false }).IsValid);
    }
}
