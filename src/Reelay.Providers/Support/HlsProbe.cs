using Microsoft.Extensions.Logging;
using Reelay.Providers.Abstractions;

namespace Reelay.Providers.Support;

/// <summary>Fetches a stream's playlist once, with the stream's own headers, to check it and read its height.</summary>
public static class HlsProbe
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(6);

    public sealed record Result(ResolvedStream Stream, HlsPlaylist Playlist);

    /// <summary>
    /// The stream with <c>Height</c> filled (master: best variant; media playlist: from the URL) and the parsed
    /// playlist, or null when the URL does not answer with an <c>#EXTM3U</c> document.
    /// </summary>
    public static async Task<Result?> FetchAsync(ProviderContext context, ResolvedStream stream, CancellationToken cancellationToken)
    {
        var response = await context.Http.SendAsync(PlaylistRequest(stream), cancellationToken);
        if (!response.IsSuccess)
        {
            context.Logger.LogDebug("Playlist {Url} not usable: {Detail}", stream.Url, response.Describe());
            return null;
        }

        var playlist = HlsPlaylist.Parse(response.Body, response.FinalUrl ?? stream.Url);
        if (!playlist.IsValid)
        {
            context.Logger.LogDebug("Playlist {Url} is not an #EXTM3U document", stream.Url);
            return null;
        }

        var height = playlist.MaxHeight ?? stream.Height ?? MediaUrls.GuessHeight(stream.Url);
        return new Result(stream with { Height = height }, playlist);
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

    // Referer goes through ProviderHttpRequest.Referer so Sec-Fetch-Site matches it; the rest are overrides.
    private static ProviderHttpRequest PlaylistRequest(ResolvedStream stream)
    {
        var headers = new Dictionary<string, string>(stream.Headers, StringComparer.OrdinalIgnoreCase);
        headers.Remove("Referer", out var referer);
        return new ProviderHttpRequest
        {
            Url = stream.Url,
            Referer = Uri.TryCreate(referer, UriKind.Absolute, out var refererUri) ? refererUri : null,
            Headers = headers,
            Timeout = DefaultTimeout,
        };
    }
}
