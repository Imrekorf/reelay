using System.Text.Json;
using System.Text.Json.Nodes;
using Reelay.Providers.Abstractions;
using Reelay.Providers.Support;

namespace Reelay.Providers.Providers;

/// <summary>
/// MoviesAPI (VidSpark player): <c>/api/vidora/v1/{movie|tv}/…</c> with the player's <c>x-player-key</c> returns
/// HLS master URLs and WebVTT tracks. The CDN wants the site as Referer/Origin.
/// </summary>
public sealed class MoviesApiProvider : EmbedProviderBase
{
    public const string PlayerKeySetting = "PlayerKey";
    public const string SourcesPathSetting = "SourcesPath";

    /// <summary><c>x-player-key</c> constant from the player bundle.</summary>
    public const string DefaultPlayerKey = "3a67e8866ae1d2bb9e81fe7f73315a56eb3bdf5e3e755c7554c8be6910aa6b13";

    public MoviesApiProvider()
        : base("moviesapi", "MoviesAPI", "https://moviesapi.to",
        [
            new ProviderSettingDefinition(PlayerKeySetting, "x-player-key header the player sends (from its JS bundle).", DefaultPlayerKey),
            new ProviderSettingDefinition(SourcesPathSetting, "Sources endpoint relative to BaseUrl.", "api/vidora/v1"),
        ])
    {
    }

    public sealed record Source(Uri Url, string Label, IReadOnlyList<SubtitleTrack> Subtitles);

    public override async Task<AvailabilityResult> CheckAvailabilityAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        if (!Descriptor.Supports(media.Kind))
            return AvailabilityResult.No;
        var response = await FetchSourcesAsync(media, context, cancellationToken);
        if (!response.IsSuccess)
            return ToAvailability(response);
        return ReadSources(Json.TryParse(response.Body)).Count > 0 ? AvailabilityResult.Yes : AvailabilityResult.No;
    }

    protected override async Task<ResolveResult> ResolveCoreAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        var response = await FetchSourcesAsync(media, context, cancellationToken);
        if (!response.IsSuccess)
            return Failure(response, "sources");

        var sources = ReadSources(Json.TryParse(response.Body));
        if (sources.Count == 0)
            return ResolveResult.NotFound("no sources");

        var headers = SiteHeaders(context, BaseUrl(context));
        var streams = sources.Select(s => new ResolvedStream
        {
            Url = s.Url,
            Headers = headers,
            Subtitles = s.Subtitles,
            ExpiresAt = Expiry(s.Url),
            Label = s.Label,
        }).ToList();
        return FoundOrFailed(await HlsProbe.KeepWorkingAsync(context, streams, cancellationToken), streams.Count);
    }

    /// <summary>Sources of a <c>{ result: true, sources: [{ url, source, tracks: [{ file, label }] }] }</c> answer.</summary>
    public static IReadOnlyList<Source> ReadSources(JsonNode? json)
    {
        if (json?["result"]?.GetValueKind() != JsonValueKind.True || json["sources"] is not JsonArray sources)
            return [];
        return sources
            .Select(s => Json.Url(s, "url") is { } url ? new Source(url, Json.String(s, "source") ?? "moviesapi", ReadTracks(s?["tracks"] as JsonArray)) : null)
            .OfType<Source>()
            .ToList();
    }

    /// <summary>Signed CDN URLs carry <c>s</c> (issued, unix seconds) and <c>e</c> (lifetime, seconds).</summary>
    public static DateTimeOffset? Expiry(Uri url) =>
        MediaUrls.FromUnixSeconds(MediaUrls.QueryParameter(url, "s")) is { } issued
        && long.TryParse(MediaUrls.QueryParameter(url, "e"), out var lifetime) && lifetime > 0
            ? issued.AddSeconds(lifetime)
            : null;

    private static IReadOnlyList<SubtitleTrack> ReadTracks(JsonArray? tracks) =>
        (tracks ?? [])
            .Select(t => Json.Url(t, "file") is { } file ? ToSubtitle(file, Json.String(t, "label") ?? "unknown") : null)
            .OfType<SubtitleTrack>()
            .ToList();

    private static SubtitleTrack ToSubtitle(Uri file, string label)
    {
        var extension = Path.GetExtension(file.AbsolutePath).TrimStart('.').ToLowerInvariant();
        return new SubtitleTrack(LanguageCodes.Normalize(label), label, file, extension.Length > 0 ? extension : "vtt");
    }

    private Task<ProviderHttpResponse> FetchSourcesAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        var path = RequireSetting(context, SourcesPathSetting).Trim('/') + "/" + MediaPath(media);
        var headers = new Dictionary<string, string> { ["x-player-key"] = RequireSetting(context, PlayerKeySetting) };
        return GetApiAsync(context, MediaUrls.Combine(BaseUrl(context), path), PageUrl(media, context), cancellationToken, headers);
    }
}
