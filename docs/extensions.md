# Reelay — provider extensions

Status: steps 1–8 of the [rollout](#rollout) are implemented: Reelay ships no providers of its own.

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
* Provider settings, scores and history are keyed by provider key, so they survive reinstalling and updates.

## What exists today

* `Reelay.Providers.Abstractions` is the contract (`IMediaProvider`, `IProviderHttp`, models).
* Reelay ships no providers: the former built-ins (vixsrc, vidrock, moviesapi, vidlink, vidnest) are extensions
  in reelay-extensions, with `EmbedProviderBase` and their helpers. `Reelay.Providers` is the HTTP layer.
* [PluginLoader.cs](../src/Reelay.ExtensionHost/PluginLoader.cs) loads sideloaded DLLs into non-collectible
  `AssemblyLoadContext`s once per process, and installed extensions into collectible ones.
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
  common/Reelay.Extensions.Common/       EmbedProviderBase, MediaUrls, Json
  src/vidrock/   Reelay.Extension.Vidrock.csproj  extension.json  icon.png
  src/vixsrc/    …
  tests/                                 offline fixture tests + live tests
  .github/workflows/publish.yml
```

`Reelay.Extensions.Common` is shipped **inside every package**. Each extension has its own load context, so
different Common versions coexist and a fix in `EmbedProviderBase` or `MediaUrls` needs no Reelay release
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

`hosts` is the HTTP allowlist (see [HTTP gateway](#http-gateway)): the sites the provider calls, as
`example.com`, `*.example.com` or `*` on its own. CDN hosts of the streams it returns need no entry, because Reelay
checks those streams itself ([Stream check](#stream-check)). One extension holds one provider for now; the index
format already allows several.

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
swaps it into the registry's snapshot; calls in progress keep their instance.
When the host is down, remote providers answer `Unreachable` and the existing cooldown applies; the host is
retried every 5 s.

Installed extensions reach the host through `SetExtensions` (the full list of `{id, version, assembly}`): the
host keeps versions it already has, loads new ones into a collectible load context each, swaps its snapshot and
unloads the rest. The host reports per extension whether it loaded (`ListProvidersReply.extensions`), so the
connector notices a restarted host (it has nothing loaded) and sends the list again. Every provider says which
extension it came from; the API registers it only under a key that extension's index declared.

| Setting | Where | Default (Docker image) |
| --- | --- | --- |
| `Extensions:HostSocket` | API | `/run/reelay/extension-host.sock`; empty = no extension host |
| `Extensions:GatewaySocket` | API | `/run/reelay/gateway.sock` |
| `Extensions:RefreshSeconds` | API | `30` |
| `ExtensionHost:Socket`, `ExtensionHost:GatewaySocket` | host | as above |
| `Extensions:Directory` | API | `/data/extensions`; empty = `{App:DataDirectory}/extensions` |
| `Extensions:AllowSideloading` | API | `false` |
| `Extensions:UpdateCheckHours` | API | `6`; `0` = no update checks |
| `ExtensionHost:ExtensionsDirectory` | host | `/extensions` (the API's `/data/extensions`, read-only) |
| `ExtensionHost:PluginDirectory` | host | `/plugins` |

### HTTP gateway

All provider HTTP already goes through `IProviderHttp`; in the sandbox it is a proxy to the API, which applies:

* **Host allowlist per extension**: the `hosts` from `extension.json` plus the hosts of URL settings the admin
  set, checked per call (`ActiveCalls`). Shown before install; new hosts in an update are shown as a permission
  change (`NewHosts`). `ProviderHttp` follows redirects itself, hop by hop, and the gateway passes it the call's
  allowlist (`IHostLimitedHttp`), so a redirect to another host is refused before it is sent; credentials the
  extension set (`Cookie`, `Authorization`) are not carried to another host. Sideloaded providers may reach any
  public host.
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

### Stream check

An extension returns streams as its site lists them; `RemoteProvider` then checks them in the API with the
unrestricted client, as the downloader will fetch them (`StreamCheck` on `HlsProbe`): the HLS playlist, its best
variant and the first KB of the first segment. Dead streams are dropped (none left = `Error`), heights are filled
in, segments disguised as PNG are flagged, and a stream without subtitles gets the subtitle renditions of its
master playlist. The CDN hosts are named in API answers and change per title; checking them here keeps them out of
`hosts`, and the API fetches those URLs anyway.

### Downloader (later)

yt-dlp and ffmpeg parse untrusted media too. They need network, so they cannot join the extension sandbox,
but they can move into a third container with network yet no database, secrets or `/media` write access
(only a staging folder). This is a separate hardening step.

## Signing

* **Algorithm**: ECDSA P-256 with SHA-256 (built into .NET and openssl; no extra dependency).
* **Signed**: `index.json` (covers all package hashes) and every package (`.zip.sig`, for re-verification
  without the index).
* **Key pinning**: adding a repository is two calls: the preview fetches `publicKey.pem` and the index, checks
  them and shows the key id; adding sends that key id back and pins the key only if it is still the same.
  Reelay knows no repository of its own: every repository is added, and its key confirmed, by the admin.
* **Index checks**: signature valid, `keyId` matches the pinned key, `sequence` ≥ the last accepted one
  (rollback protection). A refused index leaves the last good one in use and shows the error on the repo.
* **Install checks**: package SHA-256 matches the signed index and its own signature verifies. Verification
  happens in the API before any file reaches the sandbox.
* **At rest**: once per API process each installed folder is hashed (paths and contents) and compared with
  `InstalledExtension.ContentSha256`, taken at install; a mismatch keeps the extension from the host until it
  is installed again. The host mounts the folder read-only, so only the API can write it.
* **Rotation**: an index signed by the current key announces `nextKey` (a key id); once an index signed by that
  key arrives (its `publicKey.pem` must have that id) it is pinned. A lost or leaked key means removing and
  re-adding the repository.
* **Private repositories**: a GitHub repository can be added with an access token (fine-grained, Contents
  read-only), stored encrypted. Reelay then reads files through the GitHub API (`api.github.com/repos/…/contents`)
  and sends the token nowhere else. `PUT api/extensions/repositories/{id}/token` replaces an expired one.
* **Sideloading** (`/plugins`) is unsigned and runs in the sandbox as well; the API ignores those providers
  unless `Extensions:AllowSideloading=true`.

## Host side

### Data

| Table | Columns |
| --- | --- |
| `ExtensionRepository` | `Id`, `BaseUrl`, `SourceUrl`, `Name`, `PublicKeyPem`, `KeyId`, `NextKeyId`, `AccessToken` (encrypted), `LastSequence`, `IndexJson` (last verified), `AddedAt`, `LastFetchedAt`, `LastError` |
| `InstalledExtension` | `Id` (extension id), `RepositoryId`, `Name`, `Version`, `Assembly`, `PackageSha256`, `ContentSha256`, `Hosts`, `ProviderKeys`, `AutoUpdate` (default on), `InstalledAt` |

Enabled state stays in `ProviderState`: installing adds providers, enabling them is separate.

### Services (`Reelay.Extensions`)

* `RepositorySource`: a GitHub URL (`github.com/owner/repo` → `raw.githubusercontent.com/owner/repo/repo/`)
  or an https `index.json` URL. `RepositoryClient` downloads with size limits through an HttpClient that refuses
  the local network. `IndexVerifier` checks signature, key id, sequence and every field of the index.
* `ExtensionRepositoryService`: preview, add (pin), refresh (rotation, replay check), token, remove.
* `ExtensionInstaller`: download → SHA-256 against the index + package signature → unpack to a staging folder
  (zip slip, entry count and size capped, files 0644) → check `extension.json` → move to
  `/data/extensions/{id}/{version}/` → record → `SetExtensions` → delete the old version. Provider keys of
  another installed extension are refused.
* `ExtensionCatalog`: what the repositories offer (installed, update, compatible, new hosts) and what is
  installed (loaded or why not).
* `ExtensionUpdateService` (`BackgroundService`): a minute after start and then every
  `Extensions:UpdateCheckHours` runs `ExtensionUpdater`, which refreshes every repository and installs the
  updates of extensions with auto-update on. An update that adds hosts is only flagged: the admin approves new
  hosts by updating by hand. A failed refresh or install is logged and keeps the installed version.
* `ProviderRegistry`: immutable snapshot swapped on install/update/uninstall; `RegisteredProvider` carries
  `ExtensionId`, `Version` and `Source` (`Repository`, `Sideloaded`). In-flight calls keep their instance.

### API (admin role)

```
GET    api/extensions/repositories
POST   api/extensions/repositories/preview      { url, accessToken? } → name, keyId
POST   api/extensions/repositories              { url, accessToken?, keyId }
POST   api/extensions/repositories/{id}/refresh
PUT    api/extensions/repositories/{id}/token   { accessToken }
DELETE api/extensions/repositories/{id}         only when none of its extensions is installed
GET    api/extensions/available                 merged index with installed/update/compatible/new hosts
GET    api/extensions/installed                 with load state
POST   api/extensions/{id}/install              latest version (also reinstalls changed files)
POST   api/extensions/{id}/update
PUT    api/extensions/{id}/auto-update          { enabled }
DELETE api/extensions/{id}
```

### Web UI — Settings → Extensions

[ExtensionsTab.razor](../src/Reelay.Web/Components/Pages/Settings/ExtensionsTab.razor), admin only:

* **Installed**: name, provider keys, version, hosts, load state (loaded, not loaded with the host's reason, or
  no extension host). "Update to x.y" when a repository has a newer version; the hosts that version adds are
  highlighted. An auto-update switch per extension. A version that failed to load can be reinstalled. Uninstall asks for confirmation.
* **Available**: what the repositories offer and is not installed: name, version, movies/TV, NSFW, the hosts it
  may reach (`*` is flagged as "any host"), repository, changelog, Install. Versions built for a newer contract
  cannot be installed.
* **Repositories**: add by URL (optionally private, with a GitHub token) in two steps: **Check** shows the name,
  extension count and the full key id; **Trust and add** pins exactly that key. Per repository: refresh, set or
  remove the token, remove; the last fetch error is shown.

The Providers tab stays where providers are enabled, ordered and configured; a provider from an installed
extension says "from {extension} v{version}", a sideloaded one "Plugin".

Left for later: icons (a private repository's icons need its token, so the API would have to serve them).

## Migration

Done in step 7:

1. `Providers/*`, `EmbedProviderBase` and `Support/*` moved to `reelay-extensions` with their tests; keys stay.
   `HlsProbe` and `HlsPlaylist` stay in Reelay for the [stream check](#stream-check) (`Reelay.Extensions/Streams`).
2. `Reelay.Providers` keeps only the HTTP layer (a rename to `Reelay.Providers.Http` can come later).
3. Reelay knows no repository: after the upgrade it starts without providers until the admin adds a repository
   (for example `https://github.com/Imrekorf/reelay-extensions`) and installs extensions. `ProviderState` rows
   and provider settings are keyed by provider key, so a reinstalled former built-in finds them again.
4. Compose has the `reelay-extension-host` service; `/plugins` moved to it. `/data/extensions` lives in the
   existing `/data` volume.

Without an extension host (`Extensions:HostSocket` empty) Reelay has no providers; extensions can still be
installed and are loaded once a host is configured.

## Rollout

| # | Step | Needs |
| --- | --- | --- |
| 1 | Contract: `AssemblyVersion` + `ProviderAbi`, ABI check in the loader, `IProviderHttp.ImpersonationTarget` (done) | — |
| 2 | `StreamSanitizer`, no-local-network rule in `ProviderHttp`/curl-impersonate (done) | — |
| 3 | Extension host process, gRPC channel, `RemoteProvider`, proxied `IProviderHttp`, sidecar container (done) | 1 |
| 4 | `reelay-extensions` repo, `extension.json`, signed CI publishing (done) | 1 |
| 5 | Repository client, installer, tables, API (done) | 3, 4 |
| 6 | Extensions UI (done) | 5 |
| 7 | Cutover: remove built-ins (done) | 5 |
| 8 | Update service (done) | 5 |
| 9 | Downloader container (optional) | — |
