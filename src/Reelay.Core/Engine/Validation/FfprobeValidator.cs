using System.Globalization;
using System.Text.Json;
using System.Text;
using Microsoft.Extensions.Options;
using Reelay.Core.Infrastructure;
using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Engine.Validation;

/// <summary><see cref="IMediaValidator"/> based on <c>ffprobe -print_format json</c>.</summary>
public sealed class FfprobeValidator(
    IOptionsMonitor<DownloaderOptions> downloaderOptions,
    IOptionsMonitor<ValidationOptions> validationOptions) : IMediaValidator
{
    public async Task<ValidationResult> ValidateAsync(string path, ExpectedRuntime? expected, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return new ValidationResult(false, null, "file does not exist");

        var size = new FileInfo(path).Length;
        if (size == 0)
            return new ValidationResult(false, null, "file is empty");

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var run = await ProcessRunner.RunAsync(
            downloaderOptions.CurrentValue.FfprobePath,
            ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", path],
            line => stdout.AppendLine(line),
            line => stderr.AppendLine(line),
            TimeSpan.FromMinutes(2),
            cancellationToken).ConfigureAwait(false);

        if (run.StartError is not null)
            return new ValidationResult(false, null, run.StartError);
        if (run.ExitCode != 0)
            return new ValidationResult(false, null, $"ffprobe failed: {Truncate(stderr.ToString().Trim(), 300)}");

        MediaFileInfo info;
        try
        {
            info = Parse(stdout.ToString(), size);
        }
        catch (JsonException ex)
        {
            return new ValidationResult(false, null, $"unreadable ffprobe output: {ex.Message}");
        }

        return Evaluate(info, expected, validationOptions.CurrentValue);
    }

    public static ValidationResult Evaluate(MediaFileInfo info, ExpectedRuntime? expected, ValidationOptions options)
    {
        if (info.VideoCodec is null)
            return new ValidationResult(false, info, "no video stream");
        if (options.RequireAudio && info.AudioCodec is null)
            return new ValidationResult(false, info, "no audio stream");
        if (info.Duration <= TimeSpan.Zero)
            return new ValidationResult(false, info, "unknown or zero duration");
        if (expected is { Minutes: > 0 } && Tolerance(expected, options) is var tolerance and > 0)
        {
            var actual = info.Duration.TotalMinutes;
            if (Math.Abs(actual - expected.Minutes) > tolerance)
                return new ValidationResult(false, info,
                    $"{(actual < expected.Minutes ? "too short" : "too long")}: {actual:0.#} min, expected " +
                    $"{expected.Minutes} ± {tolerance:0.#} min{(expected.IsExact ? "" : " (show's typical runtime)")}");
        }

        return new ValidationResult(true, info, null);
    }

    /// <summary>Allowed deviation in minutes; 0 = no runtime check.</summary>
    private static double Tolerance(ExpectedRuntime expected, ValidationOptions options)
    {
        var fraction = expected.IsExact ? options.RuntimeTolerance : options.ShowRuntimeTolerance;
        return fraction <= 0 ? 0 : Math.Max(expected.Minutes * fraction, options.MinRuntimeToleranceMinutes);
    }

    public static MediaFileInfo Parse(string json, long sizeBytes)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        double duration = 0;
        if (root.TryGetProperty("format", out var format) && TryDouble(format, "duration", out var d))
            duration = d;

        int? width = null, height = null;
        string? videoCodec = null, audioCodec = null;
        var audioLanguages = new List<string>();
        if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in streams.EnumerateArray())
            {
                var type = s.TryGetProperty("codec_type", out var t) ? t.GetString() : null;
                var codec = s.TryGetProperty("codec_name", out var c) ? c.GetString() : null;
                if (duration <= 0 && TryDouble(s, "duration", out var sd))
                    duration = Math.Max(duration, sd);

                if (type == "video")
                {
                    var attached = s.TryGetProperty("disposition", out var disp) && disp.TryGetProperty("attached_pic", out var ap) && ap.ValueKind == JsonValueKind.Number && ap.GetInt32() == 1;
                    if (attached || videoCodec is not null)
                        continue;
                    videoCodec = codec ?? "unknown";
                    width = s.TryGetProperty("width", out var w) && w.ValueKind == JsonValueKind.Number ? w.GetInt32() : null;
                    height = s.TryGetProperty("height", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetInt32() : null;
                }
                else if (type == "audio")
                {
                    audioCodec ??= codec ?? "unknown";
                    var language = s.TryGetProperty("tags", out var tags) && tags.TryGetProperty("language", out var l) ? l.GetString() : null;
                    var normalized = LanguageCodes.Normalize(language);
                    if (!audioLanguages.Contains(normalized))
                        audioLanguages.Add(normalized);
                }
            }
        }

        return new MediaFileInfo(TimeSpan.FromSeconds(duration), width, height, videoCodec, audioCodec, audioLanguages, sizeBytes);
    }

    private static bool TryDouble(JsonElement element, string name, out double value)
    {
        value = 0;
        if (!element.TryGetProperty(name, out var p))
            return false;
        return p.ValueKind switch
        {
            JsonValueKind.Number => p.TryGetDouble(out value),
            JsonValueKind.String => double.TryParse(p.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value),
            _ => false,
        };
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
