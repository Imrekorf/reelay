# Reelay — provider extensions

Status: steps 1–3 of the [rollout](#rollout) are implemented.

Providers move out of the Reelay codebase into **extensions** that are installed from an **extension
repository** (a GitHub repo), much like Mihon's extension repos. Each extension can be installed, updated and
removed on its own; each provider it brings can be enabled on its own. **Updating a provider must never require
a new Reelay release.**

Extensions are third-party code, so they run in a **sandbox** without network, secrets or files, and every
repository index is **signed**.

## Goals

* Add a repository by URL, browse its extensions, install/update/uninstall them from the settings page.
* Provider fixes ship by publishing a new extension version; Reelay picks it up without a restart.
* Extension code can never touch the database, secrets, `/media` or the local network, and cannot run programs
  on the host.
* A tampered, replayed or unsigned index or package is refused.
* Existing installs keep their provider settings, scores and history (provider keys do not change).

## What exists today

* `Reelay.Providers.Abstractions` is the contract (`IMediaProvider`, `IProviderHttp`, models).
* The built-in providers depend only on the abstractions plus helpers in `Reelay.Providers`
  (`EmbedProviderBase`, `Support/*`), never on the host's HTTP internals.
* [PluginLoader.cs](../src/Reelay.Core/Providers/PluginLoader.cs) loads DLLs from `Providers:PluginDirectory`
  into isolated, non-collectible `AssemblyLoadContext`s, once per process.
* Provider state (`ProviderState`), settings (`Providers:{key}:*`) and attempts are keyed by provider key.

## Overview

```
┌──────────── reelay-api ────────────┐        ┌──── reelay-extension-host ────┐
│ DB, secrets, /media, yt-dlp        │  unix  │ ExtensionLoader + extensions  │
│ RemoteProvider : IMediaProvider ───┼─socket─┼─► IMediaProvider.ResolveAsync │
│ HTTP gateway (allowlist, no LAN) ◄─┼────────┼── IProviderHttp (proxy)       │
│ Installer, signature checks        │        │ network_mode: none            │
│ StreamSanitizer                    │        │ read-only, no capabilities    │
└────────────────────────────────────┘        └───────────────────────────────┘
          ▲
          │ HTTPS: index.json(.sig), packages
   GitHub "repo" branch of reelay-extensions
```

## Extension repository

### Source layout (`reelay-extensions`)

```
reelay-extensions/
  Directory.Build.props                  pins the Reelay.Providers.Abstractions version
  common/Reelay.Extensions.Common/       EmbedProviderBase, HlsProbe, HlsPlaylist, MediaUrls, Json
  src/vidrock/   Reelay.Extension.Vidrock.csproj  extension.json  icon.png
  src/vixsrc/    …
  tests/                                 offline fixture tests + live tests
  .github/workflows/publish.yml
```

`Reelay.Extensions.Common` is shipped **inside every package**. Each extension has its own load context, so
different Common versions coexist and a fix in `HlsProbe` or `EmbedProviderBase` needs no Reelay release
either. That is why these helpers do not move into the abstractions.

The abstractions are referenced through a git submodule of Reelay pinned to a tag at first; later through a
NuGet package (nuget.org — GitHub Packages needs a token even to restore).

`extension.json` (hand-written):

```json
{
  "id": "vidrock",
  "name": "Vidrock",
  "version": "1.2.0",
  "hosts": ["vidrock.net", "*.vidrock.net"],
  "nsfw": false,
  "changelog": "New decryption key"
}
```

`hosts` is the HTTP allowlist (see [HTTP gateway](#http-gateway)). One extension holds one provider for now;
the index format already allows several.

### Published layout (`repo` branch)

```
index.json
index.json.sig            ECDSA P-256 signature of index.json
publicKey.pem
extensions/vidrock-1.2.0.zip
extensions/vidrock-1.2.0.zip.sig
icons/vidrock.png
```

`index.json`:

```json
{
  "formatVersion": 1,
  "name": "Reelay official",
  "keyId": "sha256:ab12…",
  "sequence": 42,
  "generatedAt": "2026-12-06T12:00:00Z",
  "nextKey": null,
  "extensions": [{
    "id": "vidrock",
    "name": "Vidrock",
    "version": "1.2.0",
    "abi": "1.0",
    "hosts": ["vidrock.net", "*.vidrock.net"],
    "providers": [{ "key": "vidrock", "displayName": "Vidrock", "movies": true, "tv": true }],
    "url": "extensions/vidrock-1.2.0.zip",
    "sha256": "…",
    "icon": "icons/vidrock.png",
    "changelog": "…"
  }]
}
```

### CI

1. Build changed extensions (`dotnet publish`).
2. Zip the output without shared assemblies (the abstractions, `Microsoft.Extensions.*`, framework).
3. SHA-256 and sign each zip.
4. Regenerate `index.json` with `sequence + 1`, sign it, push to `repo`.

The signing key is a GitHub Actions secret, only available to the publish job on `main` in a protected
environment. Pull request builds never see it.

## Contract versioning

* `Reelay.Providers.Abstractions` has an explicit `AssemblyVersion`: **major** for breaking changes,
  **minor** for additions. `ProviderAbi.Current` exposes it.
* On load, the abstractions version an assembly was compiled against (from `GetReferencedAssemblies()`) must
  have the same major and a minor ≤ the host's. Otherwise the extension is reported as incompatible instead of
  failing at runtime.
* The UI filters by the index's `abi` before downloading.

The rule that keeps the goal intact: **providers and Common change freely; only abstractions changes need a
Reelay release.** Keep the abstractions small.

## Sandbox

.NET has no in-process sandbox (Code Access Security and AppDomains are gone): any DLL in `reelay-api` can
read the database, the encryption key and `/media` and start processes. Extensions therefore run in a separate
container and talk to the API over one narrow channel.

### Extension host container

* `network_mode: none`; the only way out is a Unix socket on a small shared volume.
* `/data/extensions` mounted read-only; no `/data`, no `/media`.
* `read_only: true`, `cap_drop: [ALL]`, `security_opt: [no-new-privileges:true]`, non-root user,
  `mem_limit`, `cpus`, `pids_limit`, `tmpfs` for `/tmp`.
* Chiseled image (`aspnet:10.0-noble-chiseled`): no shell, curl or python.

A compromised extension ends up in a container with no network and no secrets; it can only send HTTP through
the gateway and return results the API validates.

### Channel

gRPC ([extensions.proto](../src/Reelay.Extensions.Protocol/extensions.proto)) over two Unix sockets in a folder
both containers mount (`/run/reelay`):

| Socket | Served by | Calls |
| --- | --- | --- |
| `extension-host.sock` | extension host | `ListProviders`, `CheckAvailability`, `Resolve` |
| `gateway.sock` | API (its own Kestrel, never the API port) | `Send` (HTTP for a running provider call) |

Each call carries a random call id and only that provider's settings (`Providers:{key}:*`); the host never sees
other configuration. The gateway serves requests only for a call id that is still running, and checks header
names and values, the destination and the content type before sending through the API's `ProviderHttp`.
Anything coming back over the socket is treated as untrusted (`ProtocolMapping`, then `StreamSanitizer`).

In the API, `RemoteProvider : IMediaProvider` proxies one remote provider, so the engine, scoring and settings
code stay unchanged. `ExtensionHostConnector` fetches the provider list every `Extensions:RefreshSeconds` and
swaps it into the registry's snapshot (built-ins win duplicate keys); calls in progress keep their instance.
When the host is down, remote providers answer `Unreachable` and the existing cooldown applies; the host is
retried every 5 s.

Step 5 adds `Load`/`Unload` for installs: the host then loads every extension version into a collectible load
context and swaps its snapshot; if an old context will not unload it restarts itself and the API reconnects.

| Setting | Where | Default (Docker image) |
| --- | --- | --- |
| `Extensions:HostSocket` | API | `/run/reelay/extension-host.sock`; empty = no extension host |
| `Extensions:GatewaySocket` | API | `/run/reelay/gateway.sock` |
| `Extensions:RefreshSeconds` | API | `30` |
| `ExtensionHost:Socket`, `ExtensionHost:GatewaySocket` | host | as above |
| `ExtensionHost:PluginDirectory` | host | `/plugins` |

### HTTP gateway

All provider HTTP already goes through `IProviderHttp`; in the sandbox it is a proxy to the API, which applies:

* **Host allowlist per extension**: the `hosts` from `extension.json` plus the hosts of URL settings the admin
  set. Shown before install; new hosts in an update are shown as a permission change.
* **No local network**: loopback, private, link-local, CGNAT, multicast and unspecified addresses are refused,
  checked on the resolved address of every connection (`SocketsHttpHandler.ConnectCallback`), so redirects and
  DNS rebinding do not get around it. The same check applies to curl-impersonate and to the stream URLs
  handed to yt-dlp. `Http:AllowPrivateNetworks` turns it off for development.

### Result validation

Provider results feed yt-dlp on the real machine, so `StreamSanitizer` checks every result (sandboxed or not):

* stream and subtitle URLs: absolute `http`/`https`, public host;
* header names are RFC 9110 tokens, values contain no control characters (no CR/LF);
* `Impersonate` is a plain target name (`chrome`, `chrome131`, `safari18_0`…);
* labels, languages and formats are length-limited; stream and subtitle counts are capped.

Invalid entries are dropped (and logged); a result left with no streams becomes `Error`.

### Downloader (later)

yt-dlp and ffmpeg parse untrusted media too. They need network, so they cannot join the extension sandbox,
but they can move into a third container with network yet no database, secrets or `/media` write access
(only a staging folder). This is a separate hardening step.

## Signing

* **Algorithm**: ECDSA P-256 with SHA-256 (built into .NET and openssl; no extra dependency).
* **Signed**: `index.json` (covers all package hashes) and every package (`.zip.sig`, for re-verification
  without the index).
* **Key pinning**: adding a repository fetches `publicKey.pem` and shows its fingerprint; the admin confirms
  and the key is pinned. Repositories from config (`Extensions:DefaultRepositories:N:Url`, `…:KeyFingerprint`)
  are pinned without a prompt.
* **Index checks**: signature valid, `keyId` matches the pinned key, `sequence` ≥ the last accepted one
  (rollback protection). A refused index leaves the last good one in use and shows the error on the repo.
* **Install checks**: package SHA-256 matches the signed index and its own signature verifies. Verification
  happens in the API before any file reaches the sandbox.
* **At rest**: each time the extension host starts, installed folders are re-hashed against
  `InstalledExtension.Sha256`; a mismatch disables the extension.
* **Rotation**: an index signed by the current key announces `nextKey`; once an index signed by that key
  arrives it is pinned. A lost or leaked key means removing and re-adding the repository.
* **Sideloading** (`/plugins`) is unsigned and runs in the sandbox as well. Until repositories exist (step 5) it
  is the only source and on whenever the folder has assemblies; from step 5 it is off unless
  `Extensions:AllowSideloading=true`.

## Host side

### Data

| Table | Columns |
| --- | --- |
| `ExtensionRepository` | `Id`, `IndexUrl`, `Name`, `PublicKey`, `LastSequence`, `LastFetchedAt`, `LastError` |
| `InstalledExtension` | `Id`, `RepositoryId`, `Version`, `Sha256`, `Path`, `Hosts`, `InstalledAt`, `AutoUpdate` |

Enabled state stays in `ProviderState`: installing adds providers, enabling them is separate.

### Services (`Reelay.Core/Extensions/`)

* `RepositoryClient`: accepts a GitHub URL (`github.com/owner/repo` →
  `raw.githubusercontent.com/owner/repo/repo/index.json`) or an `index.json` URL; fetches, verifies and caches.
* `ExtensionInstaller`: download → hash + signature → unpack to a staging folder (zip-slip checked) →
  atomic rename to `/data/extensions/{id}/{version}/` → tell the host to load → record → delete the old
  version.
* `ExtensionUpdateService` (`BackgroundService`): every `Extensions:UpdateCheckHours` (default 6) refreshes
  repositories, flags updates, installs the ones with auto-update on.
* `ProviderRegistry`: immutable snapshot swapped on install/update/uninstall; `RegisteredProvider` carries
  `ExtensionId`, `Version` and `Source` (`Repository`, `Sideloaded`). In-flight calls keep their instance.

### API (admin role)

```
GET    api/extensions/repositories        POST (url)   DELETE {id}
GET    api/extensions/available           merged index with installed/update/incompatible flags
GET    api/extensions/installed
POST   api/extensions/{id}/install        latest compatible version
POST   api/extensions/{id}/update
DELETE api/extensions/{id}
PATCH  api/extensions/{id}                { autoUpdate }
```

### Web UI — Settings → Extensions

* **Repositories**: list, add by URL, key fingerprint confirmation.
* **Available**: icon, name, version, movies/TV, hosts, Install.
* **Installed**: version, "update to x.y" (with new hosts highlighted), auto-update, Uninstall.

The Providers tab stays where providers are enabled, ordered and configured, plus "from extension X vN".

## Migration

1. Move `Providers/*`, `EmbedProviderBase` and `Support/*` with their tests to `reelay-extensions`. Keys stay.
2. `Reelay.Providers` keeps only the HTTP layer (later renamed `Reelay.Providers.Http`).
3. On first start with no repositories and no extensions, add the default repository and install every
   extension whose provider key already has a `ProviderState` row.
4. Compose gets the `reelay-extension-host` service; `/plugins` moves to it. `/data/extensions` lives in the
   existing `/data` volume.

## Rollout

| # | Step | Needs |
| --- | --- | --- |
| 1 | Contract: `AssemblyVersion` + `ProviderAbi`, ABI check in the loader, `IProviderHttp.ImpersonationTarget` (done) | — |
| 2 | `StreamSanitizer`, no-local-network rule in `ProviderHttp`/curl-impersonate (done) | — |
| 3 | Extension host process, gRPC channel, `RemoteProvider`, proxied `IProviderHttp`, sidecar container (done) | 1 |
| 4 | `reelay-extensions` repo, `extension.json`, signed CI publishing | 1 |
| 5 | Repository client, installer, tables, API | 3, 4 |
| 6 | Extensions UI | 5 |
| 7 | Cutover: remove built-ins, seed default repository | 5 |
| 8 | Update service | 5 |
| 9 | Downloader container (optional) | — |
