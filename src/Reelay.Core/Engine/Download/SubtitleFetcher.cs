using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Core.Infrastructure;
using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Engine.Download;

/// <summary>Downloads a stream's subtitle tracks (same headers as the stream) and converts them to SRT.</summary>
public sealed class SubtitleFetcher(
    IHttpClientFactory httpClientFactory,
    IOptionsMonitor<DownloaderOptions> options,
    ILogger<SubtitleFetcher> logger)
{
    public const string HttpClientName = "Reelay.Subtitles";

    public async Task<IReadOnlyList<SubtitleFile>> FetchAsync(DownloadSpec spec, CancellationToken cancellationToken)
    {
        var o = options.CurrentValue;
        var tracks = Select(spec.Stream.Subtitles, o.SubtitleLanguages);
        if (tracks.Count == 0)
            return [];

        var client = httpClientFactory.CreateClient(HttpClientName);
        var result = new List<SubtitleFile>();
        foreach (var track in tracks)
        {
            var language = LanguageCodes.Normalize(track.Language);
            var format = (track.Format ?? "vtt").Trim().TrimStart('.').ToLowerInvariant();
            var basePath = Path.Combine(spec.OutputDirectory, $"{spec.FileNameWithoutExtension}.{language}");
            var sourcePath = $"{basePath}.{(format == "srt" ? "srt" : format)}";
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, track.Url);
                foreach (var (name, value) in spec.Stream.Headers)
                    request.Headers.TryAddWithoutValidation(name, value);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    logger.LogInformation("Subtitle {Language} returned HTTP {Status}", language, (int)response.StatusCode);
                    continue;
                }

                var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
                if (bytes.Length == 0)
                    continue;
                await File.WriteAllBytesAsync(sourcePath, bytes, cancellationToken).ConfigureAwait(false);

                if (format == "srt")
                {
                    result.Add(new SubtitleFile(sourcePath, language));
                    continue;
                }

                var srtPath = basePath + ".srt";
                var run = await ProcessRunner.RunAsync(
                    o.FfmpegPath, ["-y", "-v", "error", "-i", sourcePath, "-f", "srt", srtPath],
                    null, null, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
                TryDelete(sourcePath);
                if (run.ExitCode == 0 && File.Exists(srtPath) && new FileInfo(srtPath).Length > 0)
                    result.Add(new SubtitleFile(srtPath, language));
                else
                {
                    TryDelete(srtPath);
                    logger.LogInformation("Could not convert {Language} subtitle ({Format}) to SRT", language, format);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                TryDelete(sourcePath);
                logger.LogInformation("Subtitle {Language} failed: {Message}", language, ex.Message);
            }
        }

        return result;
    }

    /// <summary>Tracks whose language is wanted (empty list = all), one per language, provider order kept.</summary>
    public static IReadOnlyList<SubtitleTrack> Select(IReadOnlyList<SubtitleTrack> tracks, IEnumerable<string>? wanted)
    {
        var languages = LanguageCodes.NormalizeList(wanted);
        return tracks
            .Where(t => languages.Count == 0 || languages.Contains(LanguageCodes.Normalize(t.Language)) || languages.Contains(LanguageCodes.Normalize(t.Label)))
            .GroupBy(t => LanguageCodes.Normalize(t.Language) is "und" ? LanguageCodes.Normalize(t.Label) : LanguageCodes.Normalize(t.Language))
            .Select(g => g.First() with { Language = g.Key })
            .ToList();
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
