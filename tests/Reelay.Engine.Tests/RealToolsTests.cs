using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reelay.Core.Engine.Download;
using Reelay.Core.Engine.Validation;
using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Engine.Tests;

/// <summary>
/// Opt-in: runs the real yt-dlp/aria2c/ffmpeg against local test media. Set REELAY_IT_BIN (folder with yt-dlp,
/// ffmpeg, ffprobe, aria2c) and REELAY_IT_BASE (e.g. http://127.0.0.1:18741 serving hls/index.m3u8 and movie.mp4).
/// </summary>
public class RealToolsTests
{
    private static readonly string? Bin = Environment.GetEnvironmentVariable("REELAY_IT_BIN");
    private static readonly string? Base = Environment.GetEnvironmentVariable("REELAY_IT_BASE");

    [Theory]
    [InlineData("hls/index.m3u8", "aria2c")]
    [InlineData("movie.mp4", "aria2c")]
    [InlineData("movie.mp4", "")]
    public async Task Downloads_and_validates_local_media(string path, string externalDownloader)
    {
        if (Bin is null || Base is null)
            return;

        var o = new DownloaderOptions
        {
            YtDlpPath = Path.Combine(Bin, "yt-dlp"), FfmpegPath = Path.Combine(Bin, "ffmpeg"), FfprobePath = Path.Combine(Bin, "ffprobe"),
            Aria2cPath = Path.Combine(Bin, "aria2c"), ExternalDownloader = externalDownloader, MinimumFreeSpaceGb = 0, SubtitleLanguages = [],
        };
        var monitor = new StaticMonitor<DownloaderOptions>(o);
        var downloader = new YtDlpDownloader(monitor, new TransferModeSelector(NullLogger<TransferModeSelector>.Instance),
            new SubtitleFetcher(null!, monitor, NullLogger<SubtitleFetcher>.Instance), TimeProvider.System, NullLogger<YtDlpDownloader>.Instance);
        var dir = Path.Combine(Path.GetTempPath(), "reelay-it", Guid.NewGuid().ToString("N"));
        var reports = new List<DownloadProgress>();
        var stream = new ResolvedStream { Url = new Uri($"{Base}/{path}"), Headers = new Dictionary<string, string> { ["User-Agent"] = "okhttp/4.12.0" } };

        var result = await downloader.DownloadAsync(new DownloadSpec(stream, dir, "job"), new Progress<DownloadProgress>(reports.Add), default);

        Assert.True(result.Success, result.Detail);
        Assert.EndsWith(".mkv", result.VideoPath);
        var validation = await new FfprobeValidator(monitor, new StaticMonitor<ValidationOptions>(new ValidationOptions())).ValidateAsync(result.VideoPath!, 1, default);
        Assert.True(validation.IsValid, validation.Reason);
        Assert.Equal(720, validation.Info!.Height);
        Directory.Delete(dir, true);
    }

    private sealed class StaticMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
