# Reelay

Self-hosted media downloader: search a movie or show (TMDB/OMDb), pick episodes, and Reelay finds a stream
with one of its providers, downloads it with yt-dlp and hands the file to
Radarr/Sonarr, so Jellyfin picks it up and Bazarr fetches subtitles.

* `reelay-api`: ASP.NET Core backend: queue, providers, downloads, REST API. Runs on its own.
* `reelay-web`: Blazor front-end, a client of the API.

The design is in [docs/design.md](docs/design.md). The REST API is described in
[docs/openapi.json](docs/openapi.json) (OpenAPI 3.1). A running API also serves it at `/openapi/v1.json`, with a
Scalar UI at `/scalar`, when `Api:EnableDocs` is on. A [Bruno](https://www.usebruno.com/) collection is in
[bruno/](bruno/).

## Run with Docker

```sh
cp docker-compose.reelay.yml docker-compose.yml   # or include it from your own compose file
cat > .env <<'EOF'
REELAY_OIDC_AUTHORITY=https://auth.example.com/realms/home
REELAY_OIDC_CLIENT_SECRET=...
REELAY_ENCRYPTION_KEY=...          # openssl rand -base64 32
MEDIA_ROOT=/path/to/media          # the folder Jellyfin/Radarr/Sonarr use
EOF
docker compose up -d --build
```

The web UI listens on port 5021, the API on port 5020. The API image includes yt-dlp (with curl-cffi),
ffmpeg/ffprobe and curl-impersonate.

## Configuration

Every key and its default is listed in [config.example.ini](config.example.ini). Sources, from lowest to
highest priority:

1. built-in defaults;
2. `config.ini` (`<App:DataDirectory>/config.ini`, or the path in `REELAY_CONFIG`);
3. environment variables: `Section__Key` or `REELAY_Section__Key`, e.g. `Downloader__ConcurrentFragments=8`;
4. the settings page (stored in the database; secrets are encrypted with AES-GCM).

Keys marked `(startup)` need a restart and can't be changed on the settings page. API keys (TMDB, OMDb,
Radarr, Sonarr, Jellyfin, Bazarr) are the opposite: they are set only on the settings page, and values for
them in `config.ini` or the environment are ignored (with a warning at startup). After the first start, sign
in as an admin and enter them under **Settings**; search needs the TMDB token.

The encryption key comes from `Security:EncryptionKey`, or else from a key file created in the data
directory on first start. Back the key up together with the database: without it, the stored secrets
can't be read.

## Keycloak

Create one client in your realm, used by both the web UI and the API:

| Setting                     | Value                                                         |
|-----------------------------|---------------------------------------------------------------|
| Client ID                   | `reelay` (`Oidc:ClientId`, `Auth:ClientId`)                   |
| Client authentication       | On (confidential); copy the secret to `Oidc:ClientSecret`     |
| Standard flow               | On; other flows off                                           |
| Valid redirect URIs         | `https://<web-host>/signin-oidc`                              |
| Post logout redirect URIs   | `https://<web-host>/signout-callback-oidc`                    |
| Client roles                | `reelay-user`, `reelay-admin` (`Auth:UserRole`, `Auth:AdminRole`) |
| Mapper                      | "Audience" mapper that adds `reelay` to the access token (`Auth:Audience`) |

Give users the `reelay-user` role. Give `reelay-admin` to anyone who manages settings, providers and API
keys. Leave "Revoke Refresh Token" off in the realm settings: the web UI refreshes its tokens in the
background.

Automation can use API keys instead (settings → API keys, header `X-Api-Key`).

## Providers

Providers come from extensions, installed under Settings → Extensions from signed extension repositories and
run in the `reelay-extension-host` sandbox container (see [docs/extensions.md](docs/extensions.md)). Reelay
starts without repositories: add one by URL, for example `https://github.com/Imrekorf/reelay-extensions`
(vixsrc, vidrock, moviesapi, vidlink, vidnest), with a GitHub token if it is private. Provider settings, scores
and history are kept per provider key, so an extension that brings a key Reelay knew picks them up again.
Every 6 hours (`Extensions:UpdateCheckHours`) Reelay refreshes the repositories and installs new versions of
extensions with auto-update on; a version that may reach new hosts waits until you update it yourself.

Providers resolve streams through plain HTTP/JSON (no browser) and fall back to curl-impersonate when a site
serves a bot challenge. Each provider can be enabled, disabled and configured on the settings page. Providers
are ranked by a credibility score (reliability, speed, availability), and a provider that delivered an episode
is reused for the next episodes until it fails. Unsigned plugins in the host's `/plugins` folder are used only
with `Extensions:AllowSideloading`.

## Downloads

Downloads use yt-dlp's native downloader; HLS streams fetch `Downloader:ConcurrentFragments` segments in
parallel. Files are remuxed to `Downloader:Container`, checked with ffprobe, then imported:

* `Import:Mode = Arr` (default): through Radarr/Sonarr, with a direct move as fallback;
* `Import:Mode = Direct`: moved into the library, and Jellyfin is notified.

## Development

```sh
dotnet build Reelay.sln
dotnet test Reelay.sln
dotnet run --project src/Reelay.Api      # Auth:Enabled=false in data/config.ini for local use without Keycloak
dotnet run --project src/Reelay.Web      # always needs Oidc:Authority/ClientId (a Keycloak realm)
dotnet build src/Reelay.Api -p:OpenApiGenerateDocuments=true   # regenerate docs/openapi.json
```

Requires the .NET 10 SDK, plus yt-dlp and ffmpeg on PATH to actually download.
