using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Reelay.Providers.Abstractions;
using Reelay.Providers.Support;

namespace Reelay.Providers.Providers;

/// <summary>
/// Vidrock: <c>{ApiUrl}/{movie|tv}/…</c> lists named servers whose <c>url</c> is AES-256-GCM encrypted with a
/// static key from the player bundle. Each URL is an HLS playlist; dead mirrors are dropped by a probe.
/// </summary>
public sealed class VidrockProvider : EmbedProviderBase
{
    public const string ApiUrlSetting = "ApiUrl";
    public const string KeySetting = "DecryptionKey";
    public const string LanguagesSetting = "Languages";

    /// <summary>Player bundle constant (hex AES-256 key).</summary>
    public const string DefaultKey = "7f3e9c2a8b5d1f4e6a9c3b7d2e5f8a1c4b6d9e2f5a8c1b4d7e9f2a5c8b1d4e7f";

    private const int NonceSize = 12;
    private const int TagSize = 16;

    public VidrockProvider()
        : base("vidrock", "Vidrock", "https://vidrock.net",
        [
            new ProviderSettingDefinition(ApiUrlSetting, "Source API; empty = {BaseUrl}/api."),
            new ProviderSettingDefinition(KeySetting, "AES-256-GCM key (hex) for the server URLs, from the player bundle.", DefaultKey),
            new ProviderSettingDefinition(LanguagesSetting, "Comma-separated audio languages (as the API labels them) to accept; empty = all.", "English,Original audio"),
        ])
    {
    }

    public sealed record Server(string Name, string EncryptedUrl, string? Language, string? Type);

    public override async Task<AvailabilityResult> CheckAvailabilityAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        if (!Descriptor.Supports(media.Kind))
            return AvailabilityResult.No;
        var response = await FetchServersAsync(media, context, cancellationToken);
        if (!response.IsSuccess)
            return ToAvailability(response);
        return ReadServers(Json.TryParse(response.Body), AcceptedLanguages(context)).Count > 0 ? AvailabilityResult.Yes : AvailabilityResult.No;
    }

    protected override async Task<ResolveResult> ResolveCoreAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        var response = await FetchServersAsync(media, context, cancellationToken);
        if (!response.IsSuccess)
            return Failure(response, "sources");

        var servers = ReadServers(Json.TryParse(response.Body), AcceptedLanguages(context));
        if (servers.Count == 0)
            return ResolveResult.NotFound("no servers");

        var key = Convert.FromHexString(RequireSetting(context, KeySetting));
        var headers = SiteHeaders(context, BaseUrl(context));
        var candidates = servers.Select(s => ToStream(s, key, headers)).OfType<ResolvedStream>().ToList();
        return FoundOrFailed(await HlsProbe.KeepWorkingAsync(context, candidates, cancellationToken), candidates.Count);
    }

    /// <summary>Servers that have a URL, in API order, filtered by audio language.</summary>
    public static IReadOnlyList<Server> ReadServers(JsonNode? json, IReadOnlySet<string> languages) =>
        (json as JsonObject ?? [])
            .Select(p => new Server(p.Key, Json.String(p.Value, "url") ?? string.Empty, Json.String(p.Value, "language"), Json.String(p.Value, "type")))
            .Where(s => s.EncryptedUrl.Length > 0)
            .Where(s => languages.Count == 0 || languages.Contains(s.Language ?? "Original audio"))
            .ToList();

    /// <summary>base64url(nonce[12] | ciphertext | tag[16]), AES-256-GCM, UTF-8 plaintext.</summary>
    public static string DecryptUrl(string encrypted, byte[] key)
    {
        var data = Base64UrlDecode(encrypted);
        if (data.Length < NonceSize + TagSize)
            throw new FormatException("ciphertext too short");
        var cipher = data.AsSpan(NonceSize, data.Length - NonceSize - TagSize);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(data.AsSpan(0, NonceSize), cipher, data.AsSpan(data.Length - TagSize), plain);
        return Encoding.UTF8.GetString(plain);
    }

    private static ResolvedStream? ToStream(Server server, byte[] key, IReadOnlyDictionary<string, string> headers)
    {
        if (!Uri.TryCreate(DecryptUrl(server.EncryptedUrl, key), UriKind.Absolute, out var url))
            return null;
        return new ResolvedStream
        {
            Url = url,
            Format = server.Type == "mp4" ? StreamFormat.Mp4 : StreamFormat.Hls,
            Headers = headers,
            Height = MediaUrls.GuessHeight(url),
            ExpiresAt = MediaUrls.FromUnixSeconds(MediaUrls.QueryParameter(url, "Expires")),
            AudioLanguage = LanguageCodes.ToIsoCode(server.Language),
            Label = $"{server.Name} ({server.Language})",
        };
    }

    private static byte[] Base64UrlDecode(string value)
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '='));
    }

    private IReadOnlySet<string> AcceptedLanguages(ProviderContext context) =>
        (Setting(context, LanguagesSetting) ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private Task<ProviderHttpResponse> FetchServersAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        var api = Setting(context, ApiUrlSetting)?.TrimEnd('/') ?? BaseUrl(context) + "/api";
        return GetApiAsync(context, MediaUrls.Combine(api, MediaPath(media)), PageUrl(media, context), cancellationToken);
    }
}
