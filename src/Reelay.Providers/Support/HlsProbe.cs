using Microsoft.Extensions.Logging;
using Reelay.Providers.Abstractions;

namespace Reelay.Providers.Support;

/// <summary>
/// Checks a stream as the downloader will see it: its playlist, then the start of the first segment (dead CDNs
/// often still serve playlists). Each request carries the stream's own headers.
/// </summary>
public static class HlsProbe
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(6);

    // The PNG signature is 0x89 "PNG\r\n" 0x1A "\n"; bodies arrive as text, so the ASCII part after 0x89 is compared.
    private const string PngSignatureTail = "PNG\r\n\u001a\n";
    private const string SegmentHeadRange = "bytes=0-1023";

    public sealed record Result(ResolvedStream Stream, HlsPlaylist Playlist);

    private enum SegmentCheck
    {
        Dead,
        Plain,
        Disguised,
    }

    /// <summary>
    /// The stream with <c>Height</c> (master: best variant; media playlist: from the URL) and
    /// <c>DisguisedSegments</c> filled, and the parsed playlist; null when the URL does not answer with an
    /// <c>#EXTM3U</c> document or its first segment does not answer.
    /// </summary>
    public static async Task<Result?> FetchAsync(ProviderContext context, ResolvedStream stream, CancellationToken cancellationToken)
    {
        if (await FetchPlaylistAsync(context, stream, stream.Url, cancellationToken) is not { } playlist)
            return null;

        var segment = await CheckFirstSegmentAsync(context, stream, playlist, cancellationToken);
        if (segment == SegmentCheck.Dead)
            return null;

        var height = playlist.MaxHeight ?? stream.Height ?? MediaUrls.GuessHeight(stream.Url);
        return new Result(stream with { Height = height, DisguisedSegments = segment == SegmentCheck.Disguised }, playlist);
    }

    /// <summary>Probes HLS streams in parallel and drops dead ones; other formats pass through. Order is kept.</summary>
    public static async Task<IReadOnlyList<ResolvedStream>> KeepWorkingAsync(
        ProviderContext context, IEnumerable<ResolvedStream> streams, CancellationToken cancellationToken)
    {
        var probes = streams.Select(async s => s.Format == StreamFormat.Hls
            ? (await FetchAsync(context, s, cancellationToken))?.Stream
            : s);
        var results = await Task.WhenAll(probes);
        return results.OfType<ResolvedStream>().ToList();
    }

    private static async Task<HlsPlaylist?> FetchPlaylistAsync(ProviderContext context, ResolvedStream stream, Uri url, CancellationToken cancellationToken)
    {
        var response = await context.Http.SendAsync(StreamRequest(stream, url), cancellationToken);
        if (!response.IsSuccess)
        {
            context.Logger.LogDebug("Playlist {Url} not usable: {Detail}", url, response.Describe());
            return null;
        }

        var playlist = HlsPlaylist.Parse(response.Body, response.FinalUrl ?? url);
        if (playlist.IsValid)
            return playlist;
        context.Logger.LogDebug("Playlist {Url} is not an #EXTM3U document", url);
        return null;
    }

    // The best variant is what the downloader picks.
    private static async Task<SegmentCheck> CheckFirstSegmentAsync(
        ProviderContext context, ResolvedStream stream, HlsPlaylist playlist, CancellationToken cancellationToken)
    {
        var media = playlist.IsMaster
            ? await FetchPlaylistAsync(context, stream, playlist.Variants.MaxBy(v => v.Height ?? 0)!.Url, cancellationToken)
            : playlist;
        if (media is null)
            return SegmentCheck.Dead;
        if (media.Segments.Count == 0)
            return SegmentCheck.Plain;

        var segmentUrl = media.Segments[0];
        var response = await context.Http.SendAsync(StreamRequest(stream, segmentUrl, SegmentHeadRange), cancellationToken);
        if (!response.IsSuccess)
        {
            context.Logger.LogDebug("Segment {Url} not usable: {Detail}", segmentUrl, response.Describe());
            return SegmentCheck.Dead;
        }
        return StartsWithPng(response.Body) ? SegmentCheck.Disguised : SegmentCheck.Plain;
    }

    private static bool StartsWithPng(string body) =>
        body.Length > PngSignatureTail.Length && body.AsSpan(1).StartsWith(PngSignatureTail, StringComparison.Ordinal);

    // Referer goes through ProviderHttpRequest.Referer so Sec-Fetch-Site matches it; the rest are overrides.
    private static ProviderHttpRequest StreamRequest(ResolvedStream stream, Uri url, string? range = null)
    {
        var headers = new Dictionary<string, string>(stream.Headers, StringComparer.OrdinalIgnoreCase);
        headers.Remove("Referer", out var referer);
        if (range is not null)
            headers["Range"] = range;
        return new ProviderHttpRequest
        {
            Url = url,
            Referer = Uri.TryCreate(referer, UriKind.Absolute, out var refererUri) ? refererUri : null,
            Headers = headers,
            Timeout = DefaultTimeout,
        };
    }
}
