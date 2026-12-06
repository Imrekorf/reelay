# Reelay — architecture overview

A short tour for someone who has never seen the code. For the detailed rules (scoring formulas, every
setting) see [design.md](design.md).

## What Reelay does

You pick a movie or TV show in a web page. Reelay finds a website that streams it, downloads the video,
checks it is the right one, and puts it in your Jellyfin media library.

```mermaid
flowchart LR
    U([You]) -->|search & request| R[Reelay]
    R -->|look up title, runtime, episodes| TMDB[(TMDB)]
    R -->|"where can I stream this?"| P[Streaming sites<br/>= providers]
    R -->|download video| P
    R -->|hand over the file| ARR[Radarr / Sonarr]
    ARR --> J[Jellyfin library]
    ARR --> B[Bazarr<br/>subtitles]
```

## Key concepts

| Concept | In one sentence | Where |
| --- | --- | --- |
| **Request** | "I want *this* movie / *these* episodes." One per title. | [Entities.cs](../src/Reelay.Core/Entities/Entities.cs) `MediaRequest` |
| **Job** | One file to download: the movie, or a single episode. A request has one or more. | `DownloadJob` in the same file |
| **Provider** | A plug-in that knows how to talk to one streaming website and get a video link out of it. | [Providers/](../src/Reelay.Providers/Providers/) |
| **Stream** | A video link a provider found (usually an HLS playlist = a list of small video chunks), plus the headers the site needs. | [Models.cs](../src/Reelay.Providers.Abstractions/Models.cs) `ResolvedStream` |
| **Resolve** | Asking a provider "give me streams for this title". | [IMediaProvider.cs](../src/Reelay.Providers.Abstractions/IMediaProvider.cs) |
| **Attempt** | A logged try (resolve, download, validate, import) with its outcome. Used to score providers. | `ProviderAttempt` in [Entities.cs](../src/Reelay.Core/Entities/Entities.cs) |
| **Score** | How trustworthy and fast a provider has been lately. Better providers are tried first. | [ScoreCalculator.cs](../src/Reelay.Core/Engine/Scoring/ScoreCalculator.cs) |
| **Sticky provider** | The provider that delivered the last episode is tried first for the next one. | [SelectionPlanner.cs](../src/Reelay.Core/Engine/Selection/SelectionPlanner.cs) |

## The big pieces

Reelay runs as two containers: a **web front-end** and an **API back-end**. Only the API touches the
database and does the downloading. The web app calls the API like any other client.

```mermaid
flowchart TB
    Browser([Browser]) --> Web
    subgraph Web["reelay-web (Blazor UI)"]
        Pages[Pages & components] --> Client[Reelay.Client<br/>typed HTTP client]
    end
    Client -->|REST + login token| API
    subgraph API["reelay-api"]
        Controllers --> Core
        subgraph Core["Reelay.Core (the engine)"]
            Req[Requests] --> Queue[Queue worker] --> Sel[Provider selection] --> DL[Download] --> Val[Validate]
        end
        Core --> Prov[Reelay.Providers]
        Core --> Integ[Reelay.Integrations]
        Core --> DB[(SQLite)]
    end
    Keycloak[Keycloak login] -.-> Web
    Keycloak -.-> API
    Prov --> Sites[Streaming sites]
    Integ --> Ext[TMDB · Radarr · Sonarr · Jellyfin · Bazarr]
```

| Project | Job | Start reading at |
| --- | --- | --- |
| `Reelay.Web` | The website (Blazor). No database, no business logic. | [Pages/](../src/Reelay.Web/Components/Pages/), [Media.razor](../src/Reelay.Web/Components/Pages/Media.razor) |
| `Reelay.Client` | C# client for the REST API. | [ReelayApiClient.cs](../src/Reelay.Client/ReelayApiClient.cs) |
| `Reelay.Contracts` | The data shapes sent over the API (DTOs). | [Dtos.cs](../src/Reelay.Contracts/Dtos.cs) |
| `Reelay.Api` | Web server: endpoints, login, settings, starts the engine. | [Program.cs](../src/Reelay.Api/Program.cs), [Controllers/](../src/Reelay.Api/Controllers/) |
| `Reelay.Core` | The engine: requests, queue, choosing providers, downloading, checking. | [ServiceCollectionExtensions.cs](../src/Reelay.Core/ServiceCollectionExtensions.cs) (lists every part) |
| `Reelay.Providers.Abstractions` | The provider contract. The only thing a provider depends on. | [IMediaProvider.cs](../src/Reelay.Providers.Abstractions/IMediaProvider.cs) |
| `Reelay.Providers` | The built-in providers and the HTTP tooling they share. | [EmbedProviderBase.cs](../src/Reelay.Providers/EmbedProviderBase.cs) |
| `Reelay.Integrations` | Talking to TMDB, OMDb, Radarr, Sonarr, Jellyfin, Bazarr; moving files into the library. | [LibraryImporter.cs](../src/Reelay.Integrations/Library/LibraryImporter.cs) |

## From click to file

```mermaid
sequenceDiagram
    actor User
    participant Web as reelay-web
    participant API as RequestsController
    participant RS as RequestService
    participant DB as SQLite
    participant QW as QueueWorker
    participant JP as JobProcessor

    User->>Web: Request "Show S1"
    Web->>API: POST /api/requests
    API->>RS: CreateAsync
    RS->>DB: 1 request + 1 job per episode (Pending)
    RS-->>QW: signal "new work"
    QW->>JP: ProcessAsync(job)  (a few jobs in parallel)
    JP->>DB: progress, attempts, final status
    Web->>API: poll request details
    API-->>User: progress bars, then "Completed"
```

Files: [RequestsController.cs](../src/Reelay.Api/Controllers/RequestsController.cs) →
[RequestService.cs:32](../src/Reelay.Core/Requests/RequestService.cs#L32) →
[QueueWorker.cs](../src/Reelay.Core/Engine/Queue/QueueWorker.cs) →
[JobProcessor.cs:49](../src/Reelay.Core/Engine/Queue/JobProcessor.cs#L49).

## What happens to one job

This is the heart of Reelay, [JobProcessor.cs](../src/Reelay.Core/Engine/Queue/JobProcessor.cs).

```mermaid
flowchart TD
    A[Job picked up] --> B["Plan: which providers, in what order?<br/>sticky → user's choice → best score"]
    B --> C["Resolve: ask provider for streams<br/>(slow? also ask the next one in parallel)"]
    C -->|nothing usable| N{More providers?}
    C --> D["Choose stream<br/>(meets minimum quality?)"]
    D --> E["Download with yt-dlp"]
    E -->|fails| N
    E --> F["Validate with ffprobe<br/>video + audio, runtime ≈ TMDB runtime"]
    F -->|wrong / broken| N
    F --> G["Import into library<br/>via Radarr/Sonarr, or move directly"]
    G --> H([Completed · provider becomes sticky])
    N -->|yes| C
    N -->|no| R([Retry later, Failed after max attempts])
```

| Step | File |
| --- | --- |
| Plan | [SelectionPlanner.cs](../src/Reelay.Core/Engine/Selection/SelectionPlanner.cs) |
| Resolve (with "hedging" = start a backup provider if the first is slow) | [HedgedResolver.cs](../src/Reelay.Core/Engine/Selection/HedgedResolver.cs) |
| Choose stream | [StreamChooser.cs](../src/Reelay.Core/Engine/Selection/StreamChooser.cs) |
| Download | [YtDlpDownloader.cs](../src/Reelay.Core/Engine/Download/YtDlpDownloader.cs), [YtDlpArguments.cs](../src/Reelay.Core/Engine/Download/YtDlpArguments.cs) |
| Validate | [FfprobeValidator.cs](../src/Reelay.Core/Engine/Validation/FfprobeValidator.cs) |
| Import | [LibraryImporter.cs](../src/Reelay.Integrations/Library/LibraryImporter.cs) |
| Log every try & score providers | [AttemptRecorder.cs](../src/Reelay.Core/Engine/Scoring/AttemptRecorder.cs), [ProviderScorer.cs](../src/Reelay.Core/Engine/Scoring/ProviderScorer.cs) |
| Pre-resolve the next episode while this one downloads | [LookAheadRunner.cs](../src/Reelay.Core/Engine/Queue/LookAheadRunner.cs) |

A job moves through these states (shown in the UI):

```mermaid
stateDiagram-v2
    [*] --> Pending
    Pending --> Resolving
    Resolving --> Downloading
    Downloading --> Importing
    Importing --> Completed
    Resolving --> Pending: retry later
    Downloading --> Pending: retry later
    Pending --> Failed: too many attempts
    Pending --> Cancelled
```

## Providers

Streaming sites don't offer a download button. Each one hides the real video link behind its own
tricks: an API call, an encrypted answer, a token. A **provider** is a small class that knows one site's
tricks and turns "TMDB id 550" into a list of playable stream links.

```mermaid
classDiagram
    class IMediaProvider {
        <<interface>>
        Descriptor : key, name, movies/tv, settings
        CheckAvailabilityAsync(media) "is it there? (cheap)"
        ResolveAsync(media) "give me streams"
    }
    class EmbedProviderBase {
        <<abstract>>
        BaseUrl setting
        timeouts, error mapping
        ResolveCoreAsync(media)*
    }
    IMediaProvider <|.. EmbedProviderBase
    EmbedProviderBase <|-- VidLinkProvider
    EmbedProviderBase <|-- VidrockProvider
    EmbedProviderBase <|-- VixSrcProvider
    EmbedProviderBase <|-- MoviesApiProvider
    EmbedProviderBase <|-- VidNestProvider
```

- **Contract:** [IMediaProvider.cs](../src/Reelay.Providers.Abstractions/IMediaProvider.cs). The input is a
  `MediaRef` (TMDB id, season/episode). The output is a `ResolveResult`: `Success` with streams,
  `NotAvailable`, `Blocked`, `Unreachable` or `Error` ([Models.cs](../src/Reelay.Providers.Abstractions/Models.cs)).
- **Shared base:** [EmbedProviderBase.cs](../src/Reelay.Providers/EmbedProviderBase.cs) holds the
  `BaseUrl` setting, timeouts and error handling, so each provider only writes `ResolveCoreAsync`.
- **Implementations:** one file per site in [Providers/](../src/Reelay.Providers/Providers/). See the
  table in [the Providers README](../src/Reelay.Providers/README.md) for how each one works.
- **Discovery:** every class implementing the contract is found automatically
  ([ProviderRegistry.cs](../src/Reelay.Core/Providers/ProviderRegistry.cs)). Extra providers come from
  extensions installed from signed repositories ([Installing/](../src/Reelay.Extensions/Installing/)) and run in the
  extension host sandbox ([PluginLoader.cs](../src/Reelay.ExtensionHost/PluginLoader.cs),
  [RemoteProvider.cs](../src/Reelay.Extensions/RemoteProvider.cs), [extensions.md](extensions.md)).
- **Settings:** each provider's URL and extra settings are editable on the Settings → Providers page,
  because these sites move domains often.

**Not getting blocked.** Sites try to block bots. All provider traffic goes through one HTTP helper
that sends Chrome-like headers. When a site still blocks it, the helper repeats the request with
*curl-impersonate*, which mimics Chrome's network fingerprint
([ProviderHttp.cs](../src/Reelay.Providers/Http/ProviderHttp.cs),
[CurlImpersonateClient.cs](../src/Reelay.Providers/Http/CurlImpersonateClient.cs)).

**Is the link alive?** Before a stream is used,
[HlsProbe.cs](../src/Reelay.Providers/Support/HlsProbe.cs) fetches the playlist and the first chunk.
That catches dead mirrors and chunks disguised as PNG images. For extensions Reelay runs this check itself
([StreamCheck.cs](../src/Reelay.Extensions/StreamCheck.cs)), so an extension only needs to reach its own sites.

## Data

One SQLite file ([ReelayDbContext.cs](../src/Reelay.Core/Data/ReelayDbContext.cs), entities in
[Entities.cs](../src/Reelay.Core/Entities/Entities.cs), schema changes in
[Migrations/](../src/Reelay.Api/Migrations/)).

```mermaid
erDiagram
    MediaRequest ||--o{ DownloadJob : "has"
    DownloadJob ||--o{ ProviderAttempt : "logs"
    ProviderState ||--o{ ProviderAttempt : "scored from"
    MediaRequest {
        kind tmdbId title
        preferredProvider stickyProvider minHeight
    }
    DownloadJob {
        season episode status progress
    }
    ProviderAttempt {
        provider stage outcome duration
    }
    ProviderState {
        key enabled cooldownUntil
    }
    MediaSourceCache {
        provider media available
    }
    Settings {
        key value
    }
    ApiKeys {
        name hash role
    }
```

## Settings and login

- **Settings** come in layers, later wins: defaults → `config.ini` → environment variables → changes made
  on the Settings page. Changes apply without a restart.
  [SettingsStore.cs](../src/Reelay.Api/Configuration/SettingsStore.cs),
  [Options.cs](../src/Reelay.Core/Options/Options.cs), example: [config.example.ini](../config.example.ini).
- **Login** goes through Keycloak. The web app forwards your login token to the API. Scripts can use an
  API key instead. Two roles: *user* (search, request) and *admin* (settings, providers, keys).
  [Api AuthSetup.cs](../src/Reelay.Api/Security/AuthSetup.cs), [Web AuthSetup.cs](../src/Reelay.Web/Auth/AuthSetup.cs).

## Tests

| Test project | Covers |
| --- | --- |
| [Reelay.Engine.Tests](../tests/Reelay.Engine.Tests/) | Queue, selection, scoring, validation, with fake providers |
| [Reelay.Providers.Tests](../tests/Reelay.Providers.Tests/) | Each provider against recorded/fake answers. `Category=Live` hits the real sites. |
| [Reelay.Integrations.Tests](../tests/Reelay.Integrations.Tests/) | TMDB, Arr, Jellyfin clients, file naming |
| [Reelay.Api.Tests](../tests/Reelay.Api.Tests/) | Endpoints, auth, settings |
| [Reelay.Web.Tests](../tests/Reelay.Web.Tests/) | Episode selection, Keycloak roles |
