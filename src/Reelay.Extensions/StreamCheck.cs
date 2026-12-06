using Reelay.Providers.Abstractions;
using Reelay.Providers.Support;

namespace Reelay.Extensions;

/// <summary>
/// Checks the streams an extension found as the downloader will see them, from outside the sandbox: CDN hosts are
/// named in API answers, so an extension could not reach them without allowing every host. Dead HLS streams are
/// dropped, heights filled in, and a stream without subtitles gets those its master playlist lists.
/// </summary>
internal static class StreamCheck
{
    public static async Task<ResolveResult> KeepWorkingAsync(ResolveResult result, ProviderContext context, CancellationToken cancellationToken)
    {
        if (result.Outcome != ResolveOutcome.Success || result.Streams.Count == 0)
            return result;

        var checks = await Task.WhenAll(result.Streams.Select(s => CheckAsync(s, context, cancellationToken))).ConfigureAwait(false);
        var working = checks.OfType<ResolvedStream>().ToList();
        return working.Count > 0
            ? result with { Streams = working }
            : ResolveResult.Fail(ResolveOutcome.Error, $"{result.Streams.Count} stream(s) listed, none answered");
    }

    private static async Task<ResolvedStream?> CheckAsync(ResolvedStream stream, ProviderContext context, CancellationToken cancellationToken)
    {
        if (stream.Format != StreamFormat.Hls)
            return stream;
        if (await HlsProbe.FetchAsync(context, stream, cancellationToken).ConfigureAwait(false) is not { } probe)
            return null;
        return probe.Stream.Subtitles.Count > 0 ? probe.Stream : probe.Stream with { Subtitles = probe.Playlist.SubtitleTracks() };
    }
}
