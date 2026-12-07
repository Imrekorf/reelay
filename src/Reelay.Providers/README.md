# Reelay.Providers

The HTTP layer providers run on. Reelay ships no providers: they come from extensions
([reelay-extensions](https://github.com/Imrekorf/reelay-extensions), [docs/extensions.md](../../docs/extensions.md))
and run in the extension host, which sends every request through the API's gateway to `IProviderHttp` here.

## Registration

```csharp
services.AddReelayProviders(configuration);
```

registers `ProviderHttpOptions` (section `Http`), `NetworkGuard`, `IProviderHttp` and `IHostLimitedHttp`
(both `ProviderHttp`) as singletons.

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

Providers are written in [reelay-extensions](https://github.com/Imrekorf/reelay-extensions): an extension
project with its provider, `extension.json` (the hosts it may reach) and fixture tests; its README covers
`EmbedProviderBase`, the rules and publishing. Reelay checks the streams a provider returns itself
([StreamCheck.cs](../Reelay.Extensions/Streams/StreamCheck.cs)).

## Plugins

A plugin assembly references only `Reelay.Providers.Abstractions` and implements `IMediaProvider` directly
(`EmbedProviderBase` and the other helpers ship with the extensions in reelay-extensions). Use `context.Http` for every request so headers, cookies and
impersonation stay consistent, return `ResolveResult`s instead of throwing, and put the assembly into the
extension host's plugin folder (`ExtensionHost:PluginDirectory`, `/plugins` in the `reelay-extension-host`
container) and set `Extensions:AllowSideloading=true` on the API. Plugins run there, without network;
`context.Http` sends through the API's gateway. Published extensions come from an extension repository instead
(docs/extensions.md).

The contract is versioned (`ProviderAbi.Current`, the assembly version of `Reelay.Providers.Abstractions`): a
plugin loads when it was built against the same major and an equal or lower minor version; otherwise it is skipped
with an error in the log. See [docs/extensions.md](../../docs/extensions.md).

## Tests

```bash
dotnet test tests/Reelay.Providers.Tests   # HTTP layer, network guard, contract version
```
