using System.Globalization;
using System.Text.Json.Nodes;
using Reelay.Providers.Abstractions;
using Reelay.Providers.Support;

namespace Reelay.Providers.Providers;

/// <summary>
/// VidLink: the player encrypts the TMDB id in a Go/WASM module (libsodium secretbox, time-dependent), so the
/// token comes from a token service (default: the public enc-dec.app endpoint). <c>/api/b/{movie|tv}/{token}…</c>
/// then returns MP4 files per quality (<c>type: "file"</c>) or an HLS playlist (<c>type: "hls"</c>) plus subtitles.
/// </summary>
public sealed class VidLinkProvider : EmbedProviderBase
{
    public const string TokenServiceSetting = "TokenServiceUrl";
    public const string CdnUserAgentSetting = "CdnUserAgent";

    public VidLinkProvider()
        : base("vidlink", "VidLink", "https://vidlink.pro",
        [
            new ProviderSettingDefinition(TokenServiceSetting,
                "Third-party URL returning {\"result\": \"<token>\"} for a TMDB id ({id} is replaced).",
                "https://enc-dec.app/api/enc-vidlink?text={id}"),
            // The MP4 CDN answers 428/429 to browser UAs and to any Referer: it pushes browsers through vidlink's proxy.
            new ProviderSettingDefinition(CdnUserAgentSetting, "User-Agent for the MP4 CDN, which refuses browser UAs.", "okhttp/4.12.0"),
        ])
    {
    }

    /// <summary>Resolving is two quick API calls; there is no cheaper signal.</summary>
    public override async Task<AvailabilityResult> CheckAvailabilityAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken) =>
        ToAvailability(await ResolveAsync(media, context, cancellationToken));

    protected override async Task<ResolveResult> ResolveCoreAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        var token = await FetchTokenAsync(media, context, cancellationToken);
        if (token.Failure is not null)
            return token.Failure;

        var response = await GetApiAsync(context, SourcesUrl(media, token.Value!, context), PageUrl(media, context), cancellationToken);
        if (!response.IsSuccess)
            return Failure(response, "api");

        var json = Json.TryParse(response.Body);
        var streams = json is null ? [] : ReadStreams(json, RequireSetting(context, CdnUserAgentSetting), BaseUrl(context));
        if (streams.Count == 0)
            return ResolveResult.NotFound("no stream");
        return FoundOrFailed(await HlsProbe.KeepWorkingAsync(context, streams, cancellationToken), streams.Count);
    }

    /// <summary>Streams of an <c>/api/b</c> answer, best quality first.</summary>
    public static IReadOnlyList<ResolvedStream> ReadStreams(JsonNode json, string cdnUserAgent, string siteBaseUrl)
    {
        if (json["stream"] is not JsonObject stream)
            return [];
        var subtitles = ReadCaptions(stream["captions"] as JsonArray);
        var label = Json.String(json, "sourceId");
        return Json.String(stream, "type") == "hls"
            ? ReadPlaylist(stream, siteBaseUrl, subtitles, label)
            : ReadQualities(stream, cdnUserAgent, subtitles, label);
    }

    private static IReadOnlyList<ResolvedStream> ReadPlaylist(JsonObject stream, string siteBaseUrl, IReadOnlyList<SubtitleTrack> subtitles, string? label)
    {
        if (Json.Url(stream, "playlist") is not { } playlist)
            return [];
        var headers = Json.StringMap(stream["headers"] as JsonObject);
        if (headers.Count == 0)
        {
            var origin = new Uri(siteBaseUrl).GetLeftPart(UriPartial.Authority);
            headers["Referer"] = origin + "/";
            headers["Origin"] = origin;
        }
        return [new ResolvedStream { Url = playlist, Headers = headers, Subtitles = subtitles, Label = label }];
    }

    private static IReadOnlyList<ResolvedStream> ReadQualities(JsonObject stream, string cdnUserAgent, IReadOnlyList<SubtitleTrack> subtitles, string? label) =>
        (stream["qualities"] as JsonObject ?? [])
            .Select(q => Json.Url(q.Value, "url") is { } url ? new ResolvedStream
            {
                Url = url,
                Format = Json.String(q.Value, "type") == "hls" ? StreamFormat.Hls : StreamFormat.Mp4,
                Headers = WithUserAgent(Json.StringMap(q.Value?["headers"] as JsonObject), cdnUserAgent),
                Height = ParseQuality(q.Key),
                Subtitles = subtitles,
                Label = $"{label} {q.Key}",
            } : null)
            .OfType<ResolvedStream>()
            .OrderByDescending(s => s.Height ?? 0)
            .ToList();

    private static IReadOnlyList<SubtitleTrack> ReadCaptions(JsonArray? captions) =>
        (captions ?? [])
            .Select(c => Json.Url(c, "url") is { } url ? ToSubtitle(url, Json.String(c, "language") ?? "unknown", Json.String(c, "type")) : null)
            .OfType<SubtitleTrack>()
            .ToList();

    private static SubtitleTrack ToSubtitle(Uri url, string label, string? type) =>
        new(LanguageCodes.Normalize(label), label, url, type == "srt" ? "srt" : "vtt");

    private static Dictionary<string, string> WithUserAgent(Dictionary<string, string> headers, string userAgent)
    {
        headers.TryAdd("User-Agent", userAgent);
        return headers;
    }

    private static int? ParseQuality(string quality) =>
        quality.Equals("4k", StringComparison.OrdinalIgnoreCase) ? 2160
        : int.TryParse(quality.TrimEnd('p', 'P'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var height) ? height
        : null;

    private sealed record TokenResult(string? Value, ResolveResult? Failure);

    private async Task<TokenResult> FetchTokenAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        var url = new Uri(RequireSetting(context, TokenServiceSetting)
            .Replace("{id}", media.TmdbId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
        var response = await GetApiAsync(context, url, null, cancellationToken);
        if (!response.IsSuccess)
        {
            // The token service is not the provider: a 404/403 there says nothing about the title.
            var outcome = response.Error is null ? ResolveOutcome.Error : ResolveOutcome.Unreachable;
            return new TokenResult(null, ResolveResult.Fail(outcome, $"token service: {response.Describe()}"));
        }

        var token = Json.String(Json.TryParse(response.Body), "result");
        return token is null
            ? new TokenResult(null, ResolveResult.Fail(ResolveOutcome.Error, "token service returned no token"))
            : new TokenResult(token, null);
    }

    private Uri SourcesUrl(MediaRef media, string token, ProviderContext context)
    {
        var tokenPath = media.Kind == MediaKind.Movie
            ? $"api/b/movie/{Uri.EscapeDataString(token)}"
            : $"api/b/tv/{Uri.EscapeDataString(token)}/{media.Season}/{media.Episode}";
        return MediaUrls.Combine(BaseUrl(context), tokenPath + "?multiLang=0");
    }
}
