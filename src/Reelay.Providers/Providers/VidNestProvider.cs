using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Reelay.Providers.Abstractions;
using Reelay.Providers.Support;

namespace Reelay.Providers.Providers;

/// <summary>
/// VidNest: one proxy (<c>{ApiUrl}/{server}/movie/{tmdb}</c>, <c>…/tv/{tmdb}/{s}/{e}</c>) in front of several
/// sources. Each answer is <c>{"v":2,"n":…,"d":…}</c>: AES-256-GCM with key SHA-256("{n}|{player key}"),
/// <c>d</c> = base64url(iv[12] | ciphertext | tag). Decrypted it lists stream URLs with the headers they need.
/// A server without the title answers 5xx, so that counts as "not here", not as an outage.
/// </summary>
public sealed partial class VidNestProvider : EmbedProviderBase
{
    public const string ApiUrlSetting = "ApiUrl";
    public const string KeySetting = "DecryptionKey";
    public const string ServersSetting = "Servers";

    /// <summary>Player bundle constant.</summary>
    public const string DefaultKey = "K3p8vQ2mX9rL5wZ0fN7bG1sH4tJ6dC9_y8S3wM1nQ5pL2";

    // Left out: vidlink and rpmvid (the VidLink and MoviesAPI sources Reelay already has), onehd (hangs ~15 s, then
    // 502), yflix/rogflix (their streams answer 403), allmovies (links bound to the proxy's IP), klikxxi (TLS fails).
    public const string DefaultServers = "flixhq,hollymoviehd,ophim,vidzee,nextgencloudfabric";

    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly TimeSpan ServerTimeout = TimeSpan.FromSeconds(10);
    private static readonly string[] CdnHeaders = ["Referer", "Origin", "User-Agent", "Cookie"];

    [GeneratedRegex(@"(\d{3,4})p?", RegexOptions.CultureInvariant)]
    private static partial Regex QualityHeight();

    public VidNestProvider()
        : base("vidnest", "VidNest", "https://vidnest.fun",
        [
            new ProviderSettingDefinition(ApiUrlSetting, "Source proxy the player asks.", "https://promox.vidnest.fun"),
            new ProviderSettingDefinition(KeySetting, "Key from the player bundle; answers are decrypted with SHA-256(\"{n}|{key}\").", DefaultKey),
            new ProviderSettingDefinition(ServersSetting, "Comma-separated proxy paths to ask, in order of preference.", DefaultServers),
        ])
    {
    }

    private sealed record ServerAnswer(string Server, ProviderHttpResponse Response, IReadOnlyList<ResolvedStream> Streams);

    public override async Task<AvailabilityResult> CheckAvailabilityAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        if (!Descriptor.Supports(media.Kind))
            return AvailabilityResult.No;
        return ToAvailability(Outcome(await AskServersAsync(media, context, cancellationToken)));
    }

    protected override async Task<ResolveResult> ResolveCoreAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        var answers = await AskServersAsync(media, context, cancellationToken);
        var candidates = answers.SelectMany(a => a.Streams).ToList();
        if (candidates.Count == 0)
            return Outcome(answers);
        return FoundOrFailed(await HlsProbe.KeepWorkingAsync(context, candidates, cancellationToken), candidates.Count);
    }

    /// <summary>Streams of one decrypted answer: <c>streams[]</c>, <c>sources[]</c>, a top-level <c>url</c> or <c>data.stream.playlist</c>.</summary>
    public static IReadOnlyList<ResolvedStream> ReadStreams(JsonNode? answer, string server)
    {
        if (answer is not JsonObject root)
            return [];
        var shared = Json.StringMap(root["headers"] as JsonObject);
        IEnumerable<JsonObject> items = (root["streams"] ?? root["sources"]) is JsonArray list
            ? list.OfType<JsonObject>()
            : [root["data"]?["stream"] is JsonObject stream ? Playlist(stream) : root];
        var subtitles = ReadSubtitles(root["subtitles"] as JsonArray);
        return items
            .Select(item => ToStream(item, shared, subtitles, server))
            .OfType<ResolvedStream>()
            .ToList();
    }

    /// <summary>base64url(iv[12] | ciphertext | tag[16]) with key SHA-256("{nonce}|{key}"), UTF-8 JSON plaintext.</summary>
    public static string Decrypt(string data, string nonce, string key)
    {
        var bytes = Base64Url(data);
        if (bytes.Length < NonceSize + TagSize)
            throw new FormatException("ciphertext too short");
        var cipher = bytes.AsSpan(NonceSize, bytes.Length - NonceSize - TagSize);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(SHA256.HashData(Encoding.UTF8.GetBytes($"{nonce}|{key}")), TagSize);
        aes.Decrypt(bytes.AsSpan(0, NonceSize), cipher, bytes.AsSpan(bytes.Length - TagSize), plain);
        return Encoding.UTF8.GetString(plain);
    }

    /// <summary>The decrypted answer of a <c>v:2</c> envelope; other JSON as is.</summary>
    public static JsonNode? Unwrap(JsonNode? body, string key) =>
        body is JsonObject envelope && Json.String(envelope, "v") == "2"
        && Json.String(envelope, "d") is { } data && Json.String(envelope, "n") is { } nonce
            ? JsonNode.Parse(Decrypt(data, nonce, key))
            : body;

    private async Task<IReadOnlyList<ServerAnswer>> AskServersAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        var api = RequireSetting(context, ApiUrlSetting).TrimEnd('/');
        var key = RequireSetting(context, KeySetting);
        var page = PageUrl(media, context);
        var asks = Servers(context).Select(async server =>
        {
            var response = await context.Http.SendAsync(new ProviderHttpRequest
            {
                Url = WithNonce(MediaUrls.Combine(api, $"{server}/{MediaPath(media)}")),
                Referer = page,
                Timeout = ServerTimeout,
            }, cancellationToken);
            var streams = response.IsSuccess ? ReadStreams(Unwrap(Json.TryParse(response.Body), key), server) : [];
            return new ServerAnswer(server, response, streams);
        });
        return await Task.WhenAll(asks);
    }

    // A 5xx or 404 from a server means it doesn't have the title; only when every server failed for another reason
    // (network, block) is the provider itself in trouble.
    private static ResolveResult Outcome(IReadOnlyList<ServerAnswer> answers)
    {
        if (answers.Any(a => a.Streams.Count > 0))
            return ResolveResult.Found(answers.SelectMany(a => a.Streams).ToList());
        if (answers.Count > 0 && answers.All(a => !MeansNotHere(a.Response) && !a.Response.IsSuccess))
            return Failure(answers[0].Response, answers[0].Server);
        return ResolveResult.NotFound("no server has it");
    }

    private static bool MeansNotHere(ProviderHttpResponse response) =>
        response.Error is null && (int)response.StatusCode is 404 or >= 500;

    private IEnumerable<string> Servers(ProviderContext context) =>
        (Setting(context, ServersSetting) ?? DefaultServers)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase);

    // The player adds 16 random bytes (base64url) as "_n" to every proxy request.
    private static Uri WithNonce(Uri url) =>
        new($"{url.AbsoluteUri}{(url.Query.Length > 0 ? "&" : "?")}_n={Base64UrlEncode(RandomNumberGenerator.GetBytes(16))}");

    private static JsonObject Playlist(JsonObject stream) => new() { ["url"] = Json.String(stream, "playlist"), ["type"] = "hls" };

    private static ResolvedStream? ToStream(JsonObject item, IReadOnlyDictionary<string, string> shared, IReadOnlyList<SubtitleTrack> subtitles, string server)
    {
        if (Json.Url(item, "url") is not { } url)
            return null;
        var headers = Json.StringMap(item["headers"] as JsonObject) is { Count: > 0 } own ? own : shared;
        var language = Json.String(item, "language");
        var quality = Json.String(item, "quality");
        return new ResolvedStream
        {
            Url = url,
            Format = Json.String(item, "type") == "mp4" ? StreamFormat.Mp4 : StreamFormat.Hls,
            Headers = CdnHeaders.Where(headers.ContainsKey).ToDictionary(h => h, h => headers[h], StringComparer.OrdinalIgnoreCase),
            Height = HeightOf(quality) ?? MediaUrls.GuessHeight(url),
            AudioLanguage = LanguageCodes.ToIsoCode(language),
            Subtitles = subtitles,
            Label = language is null ? server : $"{server} ({language})",
        };
    }

    private static int? HeightOf(string? quality) =>
        quality is not null && QualityHeight().Match(quality) is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;

    private static IReadOnlyList<SubtitleTrack> ReadSubtitles(JsonArray? tracks) =>
        (tracks ?? []).OfType<JsonObject>()
            .Where(t => Json.Url(t, "url") is not null)
            .Select(t =>
            {
                var url = Json.Url(t, "url")!;
                var label = Json.String(t, "lang") ?? Json.String(t, "label") ?? "unknown";
                var format = Path.GetExtension(url.AbsolutePath).TrimStart('.').ToLowerInvariant();
                return new SubtitleTrack(LanguageCodes.Normalize(label), label, url, format is "srt" or "ass" ? format : "vtt");
            })
            .ToList();

    private static byte[] Base64Url(string value)
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '='));
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
