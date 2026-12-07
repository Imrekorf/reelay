# Reelay — design

Reelay downloads movies and TV episodes from embed-style streaming providers, imports them into the
Jellyfin library (through Radarr/Sonarr, so Bazarr fetches subtitles) and keeps a history of how every
provider performed. It is the successor of Fetcherr (`lib/Fetcherr`) and reuses its lessons, not its code
structure.

## Goals compared to Fetcherr

| Fetcherr | Reelay |
| --- | --- |
| Headless Chromium per provider to capture the HLS playlist (hundreds of MB RAM, 10–45 s per provider) | Plain HTTP resolvers per provider that call the provider's JSON API / page and return the playlist. Browser-like headers; TLS impersonation (curl-impersonate) only when a site blocks .NET's `HttpClient`. No browser. |
| Searches every provider, rates every stream, picks the best | Starts with the provider the user picked (or the one that delivered the previous episode), falls back to score-ranked auto only on failure. First acceptable stream wins. |
| No memory between jobs | Every resolve/download attempt is recorded; providers get a credibility score; failing providers cool off. |
| Seerr webhook only | REST API (Keycloak JWT or API key) + Blazor UI; Seerr is a future request source. |
| Own segment prefetcher + FFmpeg | `yt-dlp` native downloader (parallel HLS fragments; `--impersonate chrome` for strict CDNs) + `ffmpeg` for remux/subtitle conversion, `ffprobe` for validation. |

## Solution layout

```
lib/Reelay/
  Reelay.sln
  config.example.ini
  Dockerfile                      targets: api, web
  docker-compose.reelay.yml
  bruno/                          API collection
  docs/design.md
  src/
    Reelay.Providers.Abstractions  IMediaProvider + models. The only thing an extension references.
    Reelay.Providers               IProviderHttp (browser headers, impersonation fallback); providers come from extensions
    Reelay.Contracts               API DTOs shared by Api, Client and Web
    Reelay.Core                    Entities, DbContext, options, service interfaces, engine (queue, selection,
                                   scoring, yt-dlp downloader, validation), provider registry + plugin loading
    Reelay.Integrations            TMDB, OMDb, Radarr, Sonarr, Jellyfin, Bazarr, library import
    Reelay.Api                     ASP.NET Core host: REST API, auth, config (ini + env + DB), encryption,
                                   background worker. Runs on its own.
    Reelay.Client                  Typed HttpClient for the API (used by Web, usable by other .NET tools)
    Reelay.Web                     Blazor Web App (interactive server). Talks to the API only through Reelay.Client.
  tests/
    Reelay.Engine.Tests, Reelay.Providers.Tests, Reelay.Api.Tests, Reelay.Integrations.Tests
```

Front-end and back-end are separate processes (two containers from one Dockerfile). The API owns the
database and the worker; the Web app has no database access and forwards the signed-in user's Keycloak
access token to the API. Anything the UI can do, the API can do.

## Providers

### Contract (`Reelay.Providers.Abstractions`)

```csharp
public interface IMediaProvider
{
    ProviderDescriptor Descriptor { get; }   // Key ("vidlink"), DisplayName, supports movies/tv, settings it accepts
    Task<AvailabilityResult> CheckAvailabilityAsync(MediaRef media, ProviderContext context, CancellationToken ct);
    Task<ResolveResult> ResolveAsync(MediaRef media, ProviderContext context, CancellationToken ct);
}
```

* `MediaRef`: kind, TMDB id, IMDb id, season/episode, title, year.
* `ProviderContext`: the provider's effective settings (base URL etc., editable in the UI — provider
  domains change often, so nothing is hardcoded beyond a default), an `IProviderHttp`, a logger.
* `ResolveResult`: outcome (`Success`, `NotAvailable`, `Blocked`, `Unreachable`, `Error`) + streams.
* `ResolvedStream`: playlist/file URL, format (HLS/MP4/DASH), headers the CDN needs (Referer, Origin, UA…),
  whether TLS impersonation is required, height if known, subtitle tracks, expiry of signed URLs.
* `CheckAvailabilityAsync` must be cheap (one request, no decryption); it powers the "N sources have this"
  count in search. Default implementation = run `ResolveAsync` with a short timeout.

### Implementations

Each provider is one class (usually deriving from `EmbedProviderBase` in reelay-extensions). A new provider = a
new `IMediaProvider` implementation in a new extension version; Reelay does not change. Implementations are
discovered by asking the extension host (`Reelay.ExtensionHost`, a sandbox container without network) for the
providers of the extensions installed from signed repositories (each in its own `AssemblyLoadContext`, sharing
`Reelay.Providers.Abstractions`). The API calls them over a Unix socket; their HTTP comes back through the API's
gateway. See [extensions.md](extensions.md).

Enabled/disabled state and settings live in the database and are editable on the settings page. A
provider that is disabled is never called. Providers that can only be resolved with a full browser are
not implemented.

### No browser: how resolution stays undetected

`IProviderHttp` (in Abstractions, implemented in `Reelay.Providers`):

* sends a consistent current-Chrome header set (UA, `sec-ch-ua*`, `Accept-Language`, `Sec-Fetch-*`),
  per-provider `Referer`/`Origin`, HTTP/2, cookies kept per provider for a short time;
* when a response looks like a bot block (403/429/503 with a Cloudflare/challenge body), retries the same
  request through `curl-impersonate` (process, `Http:ImpersonateBinary`, impersonation target configurable)
  which reproduces Chrome's TLS/HTTP2 fingerprint;
* tells the downloader the stream needs impersonation, so yt-dlp runs with `--impersonate`.

## Request flow and the fast path

```
User / API ──POST /api/requests──► MediaRequest + one DownloadJob per movie/episode (Pending)
                                         │
QueueWorker (N slots) ◄──────────────────┘
  for a job:  candidates = SelectionPlanner.Plan(job)
              for each candidate provider (in order):
                  resolve  ──fail──► record attempt, next candidate
                  download (yt-dlp) ──fail──► record, next candidate
                  validate (ffprobe: duration vs TMDB runtime, has video+audio) ──fail──► record, next
                  import (Radarr/Sonarr → Bazarr; or direct move + Jellyfin refresh)
                  record success, request.StickyProviderKey = provider; done
              nothing worked: job.Attempts++, retry later with backoff, Failed after Queue:MaxAttempts
```

`SelectionPlanner.Plan(job)` — the main speed improvement:

1. `request.StickyProviderKey` (the provider that delivered the previous episode of this request), else
   `request.PreferredProviderKey` (what the user chose; `null` = auto).
2. Then **auto**: enabled providers allowed by the request (`AllowedProviderKeys`, empty = all), ordered by
   credibility score, providers in cool-off moved to the end, providers already failed for this job in this
   attempt removed. A provider with a cached "not available" for this exact media (`MediaSourceCache`, fresh)
   goes last.
3. No global search. The first candidate's first stream with height ≥ `Selection:MinHeight` (or unknown
   height) is downloaded immediately. A lower-quality stream is accepted from a candidate when
   `Selection:AcceptLowerQuality` is on (default) — speed over perfection; it is never "rated against all".
4. **Hedging**: if candidate 1 hasn't answered within `Selection:HedgeAfterSeconds` (default 6), candidate 2
   starts resolving in parallel; the first usable answer wins, preference order is kept when both answer.
5. **Look-ahead**: while episode N downloads, the worker resolves episode N+1 with the sticky provider and
   keeps the result in memory until its expiry, so the next download starts immediately.
6. Switching provider only happens on failure: a successful episode makes that provider sticky for the rest
   of the request.

## Credibility score

Raw attempts are kept in `ProviderAttempts` (pruned after `Scoring:RetentionDays`). Per provider, over the
last `Scoring:WindowDays` with exponential recency weight (half-life `Scoring:HalfLifeDays`):

* reliability = (w·successes + 2) / (w·successes + w·failures + 4) — Bayesian prior, new providers start at 0.5;
  a download that dies at progress p counts as failure weight `0.5 + 0.5·p` (late failures waste the most).
* speed = median time-to-first-byte of resolve + download throughput, normalised to 0..1 against the other
  providers.
* availability = 1 − share of `NotAvailable` outcomes (neutral for reliability).

`score = 0.6·reliability + 0.2·speed + 0.2·availability` (weights in `Scoring:*`). `NotAvailable`,
`Cancelled` and import failures do not count against reliability. `Cooldown`: after
`Scoring:CooldownFailures` consecutive bad outcomes the provider is moved to the end of auto order for
`Scoring:CooldownMinutes`. `IProviderScorer.GetBest(IEnumerable<string> keys)` returns the best provider of
a list. Scores are computed in memory and cached for a minute.

## Search

`GET /api/search?query=` — title → TMDB multi-search (movies + TV), `tt1234567` → TMDB `/find` by IMDb id;
OMDb (optional) fills IMDb rating / extra info. Returns poster, title, overview, release date, kind,
TMDB/IMDb ids.

`GET /api/media/{kind}/{tmdbId}?providers=a,b` — details: seasons and episodes (counts + list), runtime,
genres, plus `sources`: availability per (allowed) provider via parallel `CheckAvailabilityAsync`
(timeout `Search:AvailabilityTimeoutSeconds`). For TV the check uses S1E1 (or the requested episode).

`GET /api/media/{kind}/{tmdbId}/sources?season=&episode=&providers=` — full resolve on the selected providers
(on demand, "Check sources" button): per provider: available, height, subtitle languages. Results are written
to `MediaSourceCache`, which also feeds "subtitle languages available" in the details view when known.

The provider filter (advanced search) restricts which providers are checked and is carried into the request
as `AllowedProviderKeys`.

## Library import, Jellyfin, Bazarr

Bazarr only acts on what Sonarr/Radarr know. So the default import mode (`Import:Mode = Arr`) is the
Fetcherr approach: ensure the title exists in Radarr/Sonarr (unmonitored), move the file into an import
folder, run `DownloadedMoviesScan`/`DownloadedEpisodesScan`, wait for completion. Radarr/Sonarr then notify
Jellyfin (their Connect → Jellyfin) and Bazarr picks up the new file and searches subtitles. When
`Bazarr:BaseUrl` is set, Reelay additionally asks Bazarr to search subtitles for the item right away.

`Import:Mode = Direct`: move into `Library:MoviesFolder`/`ShowsFolder` with Jellyfin naming, then
`POST /Library/Media/Updated` on Jellyfin (`Jellyfin:BaseUrl`, `Jellyfin:ApiKey`). Also the fallback when an
Arr import is rejected. Subtitles returned by the provider are saved as sidecars (`Movie (2020).en.srt`).

Folders: titles Reelay adds to Radarr/Sonarr get the Jellyfin folder name `Title (Year) [tmdbid-123]` (as in
Direct mode; without the id when `Library:IncludeTmdbIdInFolderName = false`), so Jellyfin never confuses two
titles with the same name. Titles Radarr/Sonarr already have keep their folder. A folder already tagged
`[tmdbid-123]` (or `[tmdbid=123]`) below the movies/shows folder is reused whatever the rest of its name,
so a title renamed on TMDB keeps its folder and its files are still found.

Existing files are never overwritten unasked. A request skips movies/episodes the library already has (a
Radarr/Sonarr file record, or a video in the title's Radarr/Sonarr folder or Reelay folder) unless it sets
`ReplaceExisting`; everything selected existing is a 400 naming them. Should an item turn up during the
download, the import stops before moving anything: the job becomes `NeedsConfirmation` with the staged
file kept, until the user replaces (`/replace-existing`, imports the staged file over the existing one) or
keeps (`/keep-existing`, job cancelled, staged file deleted).

Paths: everything relative to `Library:RootPath`; `Import:ArrRootPath` maps it when Radarr/Sonarr mount the
library elsewhere. Staging under `Library:StagingFolder` (dot-folder so Jellyfin ignores it).

## Configuration

Order (later wins): built-in defaults → `config.ini` (path from `REELAY_CONFIG`, default
`<DataDirectory>/config.ini`) → environment variables (`Section__Key`, also with prefix `REELAY_`) →
values saved from the settings page (database). So `config.ini`/env hold the initial settings, and an admin
can override them in the UI; "reset" in the UI removes the DB override and the ini/env value applies again.
API keys (secret settings that are not startup keys) come only from the settings page: the database layer
reports them as unset when it has no value, so ini/env can't supply them, and startup logs a warning for any
that are set there anyway. Everything is bound to options classes and read through `IOptionsMonitor`, so changes apply
without restart. See `config.example.ini` for every key.

No paths or names are hardcoded: data directory, library folders, binary locations, role names, app name,
provider base URLs are all options with defaults.

## Database

EF Core + SQLite (`Database:ConnectionString`, default in the data directory), migrations applied at
startup. Tables: `MediaRequests`, `DownloadJobs`, `ProviderAttempts`, `ProviderStates`, `MediaSourceCache`,
`Settings`, `ApiKeys`. Enums stored as strings; everything readable with any SQLite browser.

Secrets at rest: `Settings.Value` for secret settings and provider secret settings are encrypted with
AES-256-GCM (`enc:v1:<base64 nonce|cipher|tag>`). The key comes from `Security:EncryptionKey` (base64, 32
bytes, env recommended) or, when absent, is generated once into `<DataDirectory>/reelay.key` (0600). API keys
are stored as SHA-256 hashes (shown once on creation).

## Authentication

* Web: OpenID Connect against Keycloak (code flow + PKCE), cookie session, tokens saved and refreshed;
  access token forwarded to the API.
* API: JWT bearer (same Keycloak realm, audience `Auth:Audience`) **or** `X-Api-Key` header (for
  automation, Seerr in future). Keycloak roles are read from `realm_access.roles` and
  `resource_access.<client>.roles`.
* Roles (names configurable): `Auth:UserRole` (default `reelay-user`) — search, request, see own and all
  requests; `Auth:AdminRole` (`reelay-admin`) — settings, providers, API keys. API keys carry a role.
* `Auth:Enabled = false` only for local development.

## REST API (summary)

| Method | Path | Role |
| --- | --- | --- |
| GET | /api/search?query= | user |
| GET | /api/media/{kind}/{tmdbId}?providers= | user |
| GET | /api/media/{kind}/{tmdbId}/sources?season=&episode=&providers= | user |
| GET | /api/requests?status=&page=&pageSize= | user |
| GET | /api/requests/{id} (jobs + attempts) | user |
| POST | /api/requests | user |
| POST | /api/requests/{id}/cancel, /api/requests/{id}/retry | user |
| POST | /api/requests/{id}/replace-existing?jobId=, /api/requests/{id}/keep-existing?jobId= | user |
| DELETE | /api/requests/{id} | admin |
| GET | /api/providers (with score + stats) | user |
| PUT | /api/providers/{key} (enable/disable, settings) | admin |
| GET/PUT/DELETE | /api/settings, /api/settings/{key} | admin |
| GET/POST/DELETE | /api/apikeys | admin |
| GET | /api/me (name, roles, isAdmin) | user |
| GET | /api/integrations/health (TMDB, OMDb, Radarr, Sonarr, Jellyfin, Bazarr, yt-dlp/ffmpeg) | admin |
| GET | /health | none |

OpenAPI at `/openapi/v1.json` (+ Scalar UI in Development). Bruno collection in `bruno/`.

## Downloading

`yt-dlp` (`Downloader:YtDlpPath`) resolves formats, drives the download and remuxes, always with its native
downloader (`--downloader m3u8:native`, `--concurrent-fragments Downloader:ConcurrentFragments`,
`--retry-sleep fragment:exp=1:30`). A stream that needs TLS impersonation gets `--impersonate`; a download
blocked (403) without it is retried once with `Downloader:FallbackImpersonate`. Other flags: the stream's headers (`--add-header`), `--retries`/
`--fragment-retries`, `--ffmpeg-location`, `--newline --progress-template` (parsed into job progress, speed, ETA),
output into the staging folder, remux into `Downloader:Container` (mkv default). Subtitles from the provider are
downloaded with the same headers and converted to SRT with ffmpeg. `ffprobe` validates the result (duration within `Validation:RuntimeTolerance`
of the movie's or episode's TMDB runtime, `ShowRuntimeTolerance` when only the show's typical runtime is known; has video and audio). Signed URL expired (HTTP 403/410 mid-download) → re-resolve the same
provider once before falling back.

## TODO

- [ ] Faster plain MP4 downloads (vidlink). yt-dlp's native downloader uses one connection for a non-fragmented
  file; aria2c was removed because its gain was never measured. First compare one vidlink MP4 with yt-dlp and with
  `aria2c -x16`. If more connections help, download in parallel byte ranges in Reelay (HttpClient) and remux with
  ffmpeg.

## Future: Seerr

`MediaRequest.Source` already has `Seerr`, and `RequestService.CreateAsync` is the single entry point a
Seerr webhook controller will call. Not implemented now.
