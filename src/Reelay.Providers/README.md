# Reelay.Providers

Built-in streaming providers and the HTTP layer they use. Providers resolve a TMDB id to a playable
HLS playlist or MP4 file with plain HTTP calls — no browser, no site JavaScript or WASM is executed.

## Registration

```csharp
services.AddReelayProviders(configuration);
```

registers `ProviderHttpOptions` (section `Http`), `IProviderHttp` (`ProviderHttp`) and every public, concrete
`IMediaProvider` in this assembly as singletons. Adding a provider class is enough; mark a class with
`[ExcludeFromRegistration]` to keep it out.

## HTTP (`IProviderHttp`)

`ProviderHttp` sends Chrome's header set (UA, `sec-ch-ua*`, `Accept-Language`, `Sec-Fetch-*`, `Priority`;
Referer/Origin derived from `ProviderHttpRequest.Referer`), uses HTTP/2 with fallback, gzip/deflate/brotli and a
cookie jar per host that is dropped after `Http:CookieLifetimeMinutes`. It never throws for HTTP statuses;
timeouts and network errors come back as `Error`.

When a response looks like a bot challenge (`cf-mitigated`, Cloudflare/DDoS-Guard pages, captchas on
401/403/429/503) it sets `LooksBlocked` and, if `Http:ImpersonateBinary` resolves to a curl-impersonate binary,
repeats the request through it (`--impersonate <Http:ImpersonateTarget>`; wrapper scripts like
`curl_chrome131` work too). `ForceImpersonation = true` skips the plain attempt.

| Key | Default | |
| --- | --- | --- |
| `Http:UserAgent` | empty = built-in Chrome UA | client hints are derived from it |
| `Http:AcceptLanguage` | `en-US,en;q=0.9` | |
| `Http:Platform` | `Windows` | `sec-ch-ua-platform` |
| `Http:ImpersonateBinary` | `curl-impersonate` | empty or missing = off (logged once) |
| `Http:ImpersonateTarget` | `chrome` | also what yt-dlp gets as `--impersonate`; for curl-impersonate a family name becomes the newest `curl_<name>NNN` wrapper's version |
| `Http:TimeoutSeconds` | `15` | per request; `ProviderHttpRequest.Timeout` overrides |
| `Http:CookieLifetimeMinutes` | `10` | |
| `Http:MaxResponseBytes` | `8388608` | bodies are truncated beyond this |
| `Http:AllowPrivateNetworks` | `false` | off = requests to loopback/private/link-local addresses are refused (see below) |

Only absolute `http`/`https` URLs are sent. `NetworkGuard` refuses connections to the local network (router,
Jellyfin, Keycloak…): it checks the resolved addresses of every connection (`ConnectCallback`), so redirects and DNS
rebinding are covered. Neither `HttpClient` nor curl follows redirects on its own: `ProviderHttp` and
`CurlImpersonateClient` follow them hop by hop (at most 10), with each hop's cookies, and through `IHostLimitedHttp`
a caller (the extension gateway) can refuse hops to hosts it does not allow. curl is pinned to the checked addresses
(`--resolve`). `Cookie` and `Authorization` headers set by the caller are not sent on to another host.

## Writing a provider

Derive from `EmbedProviderBase`:

```csharp
public sealed class ExampleProvider : EmbedProviderBase
{
    public ExampleProvider()
        : base("example", "Example", "https://example.to",
               [new ProviderSettingDefinition("ApiKey", "Key the player sends.", "abc")])
    {
    }

    protected override async Task<ResolveResult> ResolveCoreAsync(MediaRef media, ProviderContext context, CancellationToken ct)
    {
        var api = MediaUrls.Combine(BaseUrl(context), "api/" + MediaPath(media));
        var response = await GetApiAsync(context, api, PageUrl(media, context), ct);
        if (!response.IsSuccess)
            return Failure(response, "api");             // 404 → NotAvailable, challenge → Blocked, 5xx → Unreachable

        if (Json.Url(Json.TryParse(response.Body), "file") is not { } url)
            return ResolveResult.NotFound("no file");

        var stream = new ResolvedStream { Url = url, Headers = SiteHeaders(context, BaseUrl(context)) };
        return FoundOrFailed(await HlsProbe.KeepWorkingAsync(context, [stream], ct), 1);  // checks playlist + first segment, fills Height
    }
}
```

What the base gives you:

* `Descriptor` with a `BaseUrl` setting (default = the current domain) plus your settings; `Setting`/`RequireSetting`
  fall back to the declared defaults. Keys are stable, lowercase and stored in the database — never rename one.
* `MovieTemplate`/`TvTemplate` (default `movie/{tmdb}`, `tv/{tmdb}/{season}/{episode}`), `PageUrl`, `MediaPath`;
  `MediaUrls` has `FillTemplate` (`{tmdb} {imdb} {season} {episode} {title} {year}`), `Combine`, `GuessHeight`,
  `QueryParameter`, `FromUnixSeconds`.
* `GetApiAsync` (fetch/XHR headers) and `GetPageAsync` (`document`/`iframe` navigation).
* `CheckAvailabilityAsync`: one GET of the player page. Override it when the page always answers 200 — ask the
  provider's API instead, still with one request and no decryption.
* `HlsProbe.FetchAsync` (playlist, best variant and the first KB of its first segment, with the stream's headers →
  height, parsed renditions and `DisguisedSegments` when segments hide behind a PNG) and `KeepWorkingAsync`
  (parallel probe, drops mirrors whose playlist or first segment is dead).
* `Failure`, `FoundOrFailed`, `ToAvailability` for outcome mapping; parse/decrypt exceptions thrown from
  `ResolveCoreAsync` are reported as `Error`.

Rules:

* Put exactly the headers the CDN needs into `ResolvedStream.Headers` (`SiteHeaders` gives Referer, Origin and
  the client's UA) and set `Impersonate` (to `context.Http.ImpersonationTarget`) only when the CDN rejects
  non-browser TLS.
* The engine's `StreamSanitizer` drops streams with a non-http(s) or local-network URL, invalid headers or an
  invalid impersonation target, and caps text, so return exactly what the CDN needs.
* Every host the provider talks to is a setting with the current value as default.
* Normalise subtitle languages with `LanguageCodes.Normalize` (ISO 639-1 where known).
* Porting a small, stable decoding step (base64, XOR, AES with a key from the player bundle) is fine; executing
  site JavaScript/WASM or DRM circumvention is not. A provider that needs a browser is not implemented.
* Providers are singletons: keep them stateless.

## Plugins

A plugin assembly references only `Reelay.Providers.Abstractions` and implements `IMediaProvider` directly
(the base class lives in this assembly). Use `context.Http` for every request so headers, cookies and
impersonation stay consistent, return `ResolveResult`s instead of throwing, and put the assembly into the
extension host's plugin folder (`ExtensionHost:PluginDirectory`, `/plugins` in the `reelay-extension-host`
container) and set `Extensions:AllowSideloading=true` on the API. Plugins run there, without network;
`context.Http` sends through the API's gateway. Published extensions come from an extension repository instead
(docs/extensions.md).

The contract is versioned (`ProviderAbi.Current`, the assembly version of `Reelay.Providers.Abstractions`): a
plugin loads when it was built against the same major and an equal or lower minor version; otherwise it is skipped
with an error in the log. See [docs/extensions.md](../../docs/extensions.md).

## Built-in providers

| Key | Default base URL | How it resolves |
| --- | --- | --- |
| `vixsrc` | `https://vixsrc.to` | `/api/…` → embed page → `window.masterPlaylist` token → HLS master (≤720p unless `canPlayFHD`), HLS subtitles |
| `vidrock` | `https://vidrock.net` | `/api/…` → AES-256-GCM encrypted server URLs (key setting) → HLS per server, language filter |
| `moviesapi` | `https://moviesapi.to` | `/api/vidora/v1/…` with `x-player-key` → HLS master + WebVTT |
| `vidlink` | `https://vidlink.pro` | token from `TokenServiceUrl` (third party) → `/api/b/…` → MP4 per quality (or HLS) + subtitles |
| `vidnest` | `https://vidnest.fun` | `promox.vidnest.fun/{server}/…` per server in `Servers` (parallel) → AES-256-GCM envelope (key SHA-256(`n|DecryptionKey`)) → stream list with CDN headers; 5xx = server lacks the title |

## Tests

```bash
dotnet test tests/Reelay.Providers.Tests                                         # offline, fixtures only
REELAY_LIVE_TESTS=1 dotnet test tests/Reelay.Providers.Tests --filter Category=Live  # hits the real sites
```
