# syntax=docker/dockerfile:1
#
# Three images from one file:
#   docker build --target api -t reelay-api .                         backend: REST API + download worker (yt-dlp, ffmpeg, curl-impersonate)
#   docker build --target web -t reelay-web .                         Blazor front-end (talks to the API over HTTP only)
#   docker build --target extension-host -t reelay-extension-host .   sandbox for extension providers (no network; see docs/extensions.md)
#
# Tool versions are build args so they can be bumped without editing the file.

ARG DOTNET_VERSION=10.0
ARG YTDLP_VERSION=2026.11.23
ARG CURL_IMPERSONATE_VERSION=2.3.3
ARG FFMPEG_IMAGE=docker.io/mwader/static-ffmpeg:7.1

# ---------- restore (only depends on project files, so it stays cached) ----------
FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS restore
WORKDIR /src
COPY Directory.Build.props Reelay.sln ./
COPY src/Reelay.Providers.Abstractions/*.csproj src/Reelay.Providers.Abstractions/
COPY src/Reelay.Providers/*.csproj             src/Reelay.Providers/
COPY src/Reelay.Extensions.Protocol/*.csproj   src/Reelay.Extensions.Protocol/
COPY src/Reelay.Extensions/*.csproj            src/Reelay.Extensions/
COPY src/Reelay.ExtensionHost/*.csproj         src/Reelay.ExtensionHost/
COPY src/Reelay.Contracts/*.csproj             src/Reelay.Contracts/
COPY src/Reelay.Core/*.csproj                  src/Reelay.Core/
COPY src/Reelay.Integrations/*.csproj          src/Reelay.Integrations/
COPY src/Reelay.Api/*.csproj                   src/Reelay.Api/
COPY src/Reelay.Client/*.csproj                src/Reelay.Client/
COPY src/Reelay.Web/*.csproj                   src/Reelay.Web/
RUN dotnet restore src/Reelay.Api/Reelay.Api.csproj && dotnet restore src/Reelay.Web/Reelay.Web.csproj \
 && dotnet restore src/Reelay.ExtensionHost/Reelay.ExtensionHost.csproj

# ---------- build ----------
FROM restore AS build
COPY src/ src/
# No --no-restore: the Blazor script package (_framework/blazor.web.js) is only resolved once the .razor files
# are present; the packages themselves are already cached by the restore stage.
RUN dotnet publish src/Reelay.Api/Reelay.Api.csproj -c Release -o /out/api \
 && dotnet publish src/Reelay.Web/Reelay.Web.csproj -c Release -o /out/web \
 && dotnet publish src/Reelay.ExtensionHost/Reelay.ExtensionHost.csproj -c Release -o /out/extension-host

FROM ${FFMPEG_IMAGE} AS ffmpeg

# ---------- api runtime ----------
FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION}-noble AS api
ARG YTDLP_VERSION
ARG CURL_IMPERSONATE_VERSION
ARG TARGETARCH

# yt-dlp with curl_cffi (needed for --impersonate) in a venv; python is the only extra runtime.
RUN apt-get update \
 && apt-get install -y --no-install-recommends python3 python3-venv ca-certificates curl \
 && python3 -m venv /opt/yt-dlp \
 && /opt/yt-dlp/bin/pip install --no-cache-dir "yt-dlp[default,curl-cffi]==${YTDLP_VERSION}" \
 && ln -s /opt/yt-dlp/bin/yt-dlp /usr/local/bin/yt-dlp \
 && case "${TARGETARCH:-amd64}" in amd64) CI_ARCH=x86_64 ;; arm64) CI_ARCH=aarch64 ;; *) echo "unsupported arch ${TARGETARCH}" && exit 1 ;; esac \
 && curl -fsSL "https://github.com/lexiforest/curl-impersonate/releases/download/v${CURL_IMPERSONATE_VERSION}/curl-impersonate-v${CURL_IMPERSONATE_VERSION}.${CI_ARCH}-linux-gnu.tar.gz" \
    | tar -xz -C /usr/local/bin \
 && apt-get purge -y curl && apt-get autoremove -y && rm -rf /var/lib/apt/lists/*

COPY --from=ffmpeg /ffmpeg /ffprobe /usr/local/bin/

# Fail the build early when a tool can't start.
RUN yt-dlp --version && ffmpeg -version >/dev/null && ffprobe -version >/dev/null \
 && curl-impersonate --version >/dev/null

WORKDIR /app
RUN mkdir -p /data /media && chmod 777 /data
ENV ASPNETCORE_HTTP_PORTS=8080 \
    App__DataDirectory=/data \
    Library__RootPath=/media \
    Extensions__HostSocket=/run/reelay/extension-host.sock \
    Extensions__GatewaySocket=/run/reelay/gateway.sock \
    Downloader__YtDlpPath=yt-dlp \
    Downloader__FfmpegPath=/usr/local/bin/ffmpeg \
    Downloader__FfprobePath=/usr/local/bin/ffprobe \
    Http__ImpersonateBinary=curl-impersonate \
    HOME=/data
VOLUME ["/data"]
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s \
  CMD ["python3", "-c", "import urllib.request,sys; sys.exit(0 if urllib.request.urlopen('http://localhost:8080/health', timeout=4).status == 200 else 1)"]
ENTRYPOINT ["dotnet", "Reelay.Api.dll"]
COPY --from=build /out/api .

# ---------- web runtime ----------
FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION}-noble-chiseled AS web
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 \
    App__DataDirectory=/data
VOLUME ["/data"]
EXPOSE 8080
ENTRYPOINT ["dotnet", "Reelay.Web.dll"]
COPY --from=build /out/web .

# ---------- extension host runtime (sandbox) ----------
# Runs extension providers. Give it no network, a read-only root and no capabilities; it reaches the internet only
# through the API's gateway socket in /run/reelay. See docker-compose.reelay.yml.
FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION}-noble-chiseled AS extension-host
WORKDIR /app
ENV ExtensionHost__Socket=/run/reelay/extension-host.sock \
    ExtensionHost__GatewaySocket=/run/reelay/gateway.sock \
    ExtensionHost__PluginDirectory=/plugins \
    ExtensionHost__ExtensionsDirectory=/extensions \
    DOTNET_EnableDiagnostics=0
ENTRYPOINT ["dotnet", "Reelay.ExtensionHost.dll"]
COPY --from=build /out/extension-host .
