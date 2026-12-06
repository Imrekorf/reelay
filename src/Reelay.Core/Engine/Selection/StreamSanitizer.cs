using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Engine.Selection;

/// <summary>
/// Checks provider answers before the engine uses them: streams become yt-dlp arguments and URLs the host
/// fetches, and provider code is untrusted (docs/extensions.md). A stream is dropped for a non-http(s) URL, a
/// local-network host, an invalid header, format or impersonation target; a subtitle track for a bad URL or
/// format. Text is stripped of control characters and capped. A result left without streams becomes Error.
/// </summary>
public sealed partial class StreamSanitizer(IPublicNetworkGuard network, ILogger<StreamSanitizer> logger)
{
    public const int MaxStreams = 50;
    public const int MaxSubtitles = 100;
    public const int MaxHosts = 64;
    public const int MaxHeaders = 32;
    public const int MaxHeaderValueLength = 4096;
    public const int MaxTextLength = 200;
    public const int MaxDetailLength = 1000;
    private const int MaxHeight = 8640;

    public async Task<ResolveResult> SanitizeAsync(string providerKey, ResolveResult result, CancellationToken cancellationToken)
    {
        var streams = (result.Streams ?? []).Where(s => s is not null).ToList();
        var detail = Text(result.Detail, MaxDetailLength);
        if (result.Outcome != ResolveOutcome.Success || streams.Count == 0)
            return result with { Streams = streams, Detail = detail };

        var candidates = streams.Take(MaxStreams).ToList();
        var publicHosts = await PublicHostsAsync(candidates, cancellationToken).ConfigureAwait(false);
        var kept = new List<ResolvedStream>();
        string? lastProblem = null;
        foreach (var stream in candidates)
        {
            if (Problem(stream, publicHosts) is { } problem)
            {
                logger.LogWarning("{Provider}: dropped stream {Label}: {Problem}", providerKey, Text(stream.Label), problem);
                lastProblem = problem;
                continue;
            }
            kept.Add(Clean(stream, publicHosts));
        }

        return kept.Count > 0
            ? result with { Streams = kept, Detail = detail }
            : ResolveResult.Fail(ResolveOutcome.Error, $"all streams rejected: {lastProblem}");
    }

    private async Task<IReadOnlySet<string>> PublicHostsAsync(IEnumerable<ResolvedStream> streams, CancellationToken cancellationToken)
    {
        var hosts = streams
            .SelectMany(s => SubtitlesOf(s).Select(t => t.Url).Prepend(s.Url))
            .Where(IsWebUrl)
            .Select(url => url!.Host)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxHosts);
        var checks = await Task.WhenAll(hosts.Select(async host =>
            (Host: host, IsPublic: await network.IsPublicHostAsync(host, cancellationToken).ConfigureAwait(false)))).ConfigureAwait(false);
        return checks.Where(c => c.IsPublic).Select(c => c.Host).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static string? Problem(ResolvedStream stream, IReadOnlySet<string> publicHosts)
    {
        if (!IsWebUrl(stream.Url))
            return "not an absolute http(s) URL";
        if (!publicHosts.Contains(stream.Url.Host))
            return $"{stream.Url.Host} is on the local network";
        if (!Enum.IsDefined(stream.Format))
            return "unknown format";
        if (stream.Impersonate is not null && !ImpersonationTarget().IsMatch(stream.Impersonate))
            return "invalid impersonation target";
        return HeaderProblem(stream.Headers ?? new Dictionary<string, string>());
    }

    private static string? HeaderProblem(IReadOnlyDictionary<string, string> headers)
    {
        if (headers.Count > MaxHeaders)
            return $"more than {MaxHeaders} headers";
        foreach (var (name, value) in headers)
        {
            if (name is null || !HeaderName().IsMatch(name))
                return "invalid header name";
            if (value is null || value.Length > MaxHeaderValueLength || value.Any(IsForbiddenInHeader))
                return $"invalid value for header {name}";
        }
        return null;
    }

    private static ResolvedStream Clean(ResolvedStream stream, IReadOnlySet<string> publicHosts) => stream with
    {
        Headers = stream.Headers ?? new Dictionary<string, string>(),
        Height = stream.Height is > 0 and <= MaxHeight ? stream.Height : null,
        Label = Text(stream.Label),
        AudioLanguage = Text(stream.AudioLanguage),
        Subtitles = SubtitlesOf(stream)
            .Where(t => IsWebUrl(t.Url) && publicHosts.Contains(t.Url.Host) && t.Format is not null && SubtitleFormat().IsMatch(t.Format))
            .Take(MaxSubtitles)
            .Select(t => t with { Language = Text(t.Language) ?? "und", Label = Text(t.Label) ?? string.Empty })
            .ToList(),
    };

    private static IEnumerable<SubtitleTrack> SubtitlesOf(ResolvedStream stream) => (stream.Subtitles ?? []).Where(t => t is not null);

    private static bool IsWebUrl(Uri? url) => url is { IsAbsoluteUri: true, Scheme: "http" or "https" };

    // Control characters (CR/LF would inject headers); tab is allowed by RFC 9110.
    private static bool IsForbiddenInHeader(char c) => char.IsControl(c) && c != '\t';

    private static string? Text(string? value, int maxLength = MaxTextLength) =>
        value is null ? null : new string(value.Where(c => !char.IsControl(c)).Take(maxLength).ToArray());

    // RFC 9110 token.
    [GeneratedRegex(@"^[!#$%&'*+\-.^_`|~0-9A-Za-z]+$")]
    private static partial Regex HeaderName();

    // yt-dlp --impersonate CLIENT[:OS] ("chrome", "chrome-131", "safari:ios"); never starts with '-'.
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._:-]{0,39}$")]
    private static partial Regex ImpersonationTarget();

    [GeneratedRegex(@"^[A-Za-z0-9]{1,10}$")]
    private static partial Regex SubtitleFormat();
}
