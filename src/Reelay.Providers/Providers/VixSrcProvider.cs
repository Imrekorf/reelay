using System.Text.RegularExpressions;
using Reelay.Providers.Abstractions;
using Reelay.Providers.Support;

namespace Reelay.Providers.Providers;

/// <summary>
/// VixSrc: <c>/api/{movie|tv}/…</c> gives the embed path (404 = not available); the embed page holds
/// <c>window.masterPlaylist = { params: { token, expires }, url }</c>, from which the HLS master URL is built.
/// The master carries 480p/720p (1080p only when <c>canPlayFHD</c>), audio languages and HLS subtitles.
/// </summary>
public sealed partial class VixSrcProvider : EmbedProviderBase
{
    public const string LanguageSetting = "Language";

    // The masterPlaylist object literal is short; a fixed window after its name avoids parsing nested braces.
    private const int MasterPlaylistWindow = 1000;

    public VixSrcProvider()
        : base("vixsrc", "VixSrc", "https://vixsrc.to",
        [
            new ProviderSettingDefinition(LanguageSetting, "Preferred audio language (ISO 639-1), sent as lang= to the playlist.", "en"),
        ])
    {
    }

    [GeneratedRegex(@"['""]?(?<key>token|expires)['""]?\s*:\s*['""](?<value>[^'""]*)['""]", RegexOptions.CultureInvariant)]
    private static partial Regex ParamPattern();

    [GeneratedRegex(@"\burl\s*:\s*['""](?<url>[^'""]+)['""]", RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"window\.canPlayFHD\s*=\s*true", RegexOptions.CultureInvariant)]
    private static partial Regex CanPlayFhd();

    public sealed record EmbedData(Uri PlaylistUrl, string Token, string Expires, bool CanPlayFhd);

    public override async Task<AvailabilityResult> CheckAvailabilityAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        if (!Descriptor.Supports(media.Kind))
            return AvailabilityResult.No;
        var response = await GetApiAsync(context, ApiUrl(media, context), PageUrl(media, context), cancellationToken);
        return response.IsSuccess && EmbedPath(response) is null ? AvailabilityResult.No : ToAvailability(response);
    }

    protected override async Task<ResolveResult> ResolveCoreAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        var page = PageUrl(media, context);
        var api = await GetApiAsync(context, ApiUrl(media, context), page, cancellationToken);
        if (!api.IsSuccess)
            return Failure(api, "api");
        if (EmbedPath(api) is not { } path)
            return ResolveResult.NotFound("api returned no embed");

        var embedUrl = MediaUrls.Combine(BaseUrl(context), path);
        var embed = await GetPageAsync(context, embedUrl, page, "iframe", cancellationToken);
        if (!embed.IsSuccess)
            return Failure(embed, "embed");
        if (ParseEmbed(embed.Body, embedUrl) is not { } data)
            return ResolveResult.Fail(ResolveOutcome.Error, "embed page has no masterPlaylist");

        var probe = await HlsProbe.FetchAsync(context, ToStream(data, context), cancellationToken);
        return probe is null
            ? ResolveResult.Fail(ResolveOutcome.Error, "master playlist or its first segment did not answer")
            : ResolveResult.Found(probe.Stream with { Subtitles = SubtitlesFromMaster(probe.Playlist) });
    }

    /// <summary>Subtitle renditions of the master; format <c>m3u8</c> = a WebVTT segment playlist.</summary>
    public static IReadOnlyList<SubtitleTrack> SubtitlesFromMaster(HlsPlaylist playlist) =>
        playlist.Renditions
            .Where(r => r.Type.Equals("SUBTITLES", StringComparison.OrdinalIgnoreCase) && r.Url is not null)
            .Select(r => new SubtitleTrack(LanguageCodes.Normalize(r.Language ?? r.Name), r.Name ?? r.Language ?? "unknown", r.Url!, "m3u8"))
            .ToList();

    public static EmbedData? ParseEmbed(string html, Uri embedUrl)
    {
        var start = html.IndexOf("window.masterPlaylist", StringComparison.Ordinal);
        if (start < 0)
            return null;
        var block = html.Substring(start, Math.Min(MasterPlaylistWindow, html.Length - start));

        var parameters = ParamPattern().Matches(block)
            .GroupBy(m => m.Groups["key"].Value)
            .ToDictionary(g => g.Key, g => g.First().Groups["value"].Value);
        var url = UrlPattern().Match(block);
        if (!parameters.TryGetValue("token", out var token) || !parameters.TryGetValue("expires", out var expires) || !url.Success)
            return null;

        return new EmbedData(new Uri(embedUrl, url.Groups["url"].Value), token, expires, CanPlayFhd().IsMatch(html));
    }

    /// <summary><c>{url}?token=…&amp;expires=…[&amp;h=1]&amp;lang=…</c>; <c>h=1</c> without <c>canPlayFHD</c> is answered with 403.</summary>
    public static Uri BuildPlaylistUrl(EmbedData data, string? language)
    {
        var builder = new UriBuilder(data.PlaylistUrl);
        var parts = new List<string> { $"token={Uri.EscapeDataString(data.Token)}", $"expires={Uri.EscapeDataString(data.Expires)}" };
        if (builder.Query.Length > 1)
            parts.Insert(0, builder.Query.TrimStart('?'));
        if (data.CanPlayFhd)
            parts.Add("h=1");
        if (!string.IsNullOrWhiteSpace(language))
            parts.Add($"lang={Uri.EscapeDataString(language)}");
        builder.Query = string.Join('&', parts);
        return builder.Uri;
    }

    private ResolvedStream ToStream(EmbedData data, ProviderContext context)
    {
        var language = Setting(context, LanguageSetting);
        return new()
        {
            Url = BuildPlaylistUrl(data, language),
            Format = StreamFormat.Hls,
            Headers = SiteHeaders(context, BaseUrl(context)),
            AudioLanguage = LanguageCodes.ToIsoCode(language),
            ExpiresAt = MediaUrls.FromUnixSeconds(data.Expires),
            Label = Descriptor.Key,
        };
    }

    private static string? EmbedPath(ProviderHttpResponse api) => Json.String(Json.TryParse(api.Body), "src");

    private Uri ApiUrl(MediaRef media, ProviderContext context) => MediaUrls.Combine(BaseUrl(context), "api/" + MediaPath(media));
}
