# Discord requires the DAVE (end-to-end encryption) voice protocol. Without the
# native libdave library the voice gateway closes every connection with 4017.
FROM debian:bookworm-slim AS libdave
ARG LIBDAVE_VERSION=v1.2.0
ARG TARGETARCH
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl unzip ca-certificates \
    && rm -rf /var/lib/apt/lists/*
RUN set -eux; \
    case "${TARGETARCH:-amd64}" in \
        amd64) asset=libdave-Linux-X64-boringssl.zip ;; \
        arm64) asset=libdave-Linux-ARM64-boringssl.zip ;; \
        *) echo "Unsupported architecture: ${TARGETARCH}" >&2; exit 1 ;; \
    esac; \
    curl -fsSL -o /tmp/libdave.zip \
        "https://github.com/discord/libdave/releases/download/${LIBDAVE_VERSION}/cpp/${asset}"; \
    unzip -j /tmp/libdave.zip 'lib/libdave.so' -d /libdave; \
    rm /tmp/libdave.zip

# yt-dlp resolves YouTube URLs/searches to audio stream URLs. The standalone
# binary bundles its own Python runtime; pin the release for reproducible builds.
FROM debian:bookworm-slim AS ytdlp
ARG YTDLP_VERSION=2026.11.23
ARG TARGETARCH
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl ca-certificates \
    && rm -rf /var/lib/apt/lists/*
RUN set -eux; \
    case "${TARGETARCH:-amd64}" in \
        amd64) asset=yt-dlp_linux ;; \
        arm64) asset=yt-dlp_linux_aarch64 ;; \
        *) echo "Unsupported architecture: ${TARGETARCH}" >&2; exit 1 ;; \
    esac; \
    curl -fsSL -o /yt-dlp \
        "https://github.com/yt-dlp/yt-dlp/releases/download/${YTDLP_VERSION}/${asset}"; \
    chmod 0755 /yt-dlp

FROM mcr.microsoft.com/dotnet/runtime:8.0-noble AS base
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg libopus-dev libsodium-dev ca-certificates \
    && rm -rf /var/lib/apt/lists/*
# libdave is installed in the base stage (not the final stage) so that Visual
# Studio's "Fast Mode" debug container, which builds only this stage and
# bind-mounts the build output over /app, also gets the library.
COPY --from=libdave /libdave/libdave.so /usr/local/lib/libdave.so
# Discord.Net P/Invokes the extensionless name "libdave", so provide both names
# outside /app; anything placed in /app is hidden by Fast Mode's bind mount.
RUN chmod 0755 /usr/local/lib/libdave.so \
    && ln -s /usr/local/lib/libdave.so /usr/local/lib/libdave \
    && ldconfig
COPY --from=ytdlp /yt-dlp /usr/local/bin/yt-dlp
ENV LD_LIBRARY_PATH=/usr/local/lib
WORKDIR /app
USER $APP_UID

FROM mcr.microsoft.com/dotnet/sdk:8.0-noble AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
# The locally built Discord.Net packages (DAVE/MLS fix for discord-net/Discord.Net#3281)
# are restored from the repo-local feed declared in nuget.config.
COPY nuget.config ./
COPY local-packages/ local-packages/
COPY PlexDiscordBot/PlexDiscordBot.csproj PlexDiscordBot/
RUN dotnet restore PlexDiscordBot/PlexDiscordBot.csproj
COPY PlexDiscordBot/ PlexDiscordBot/
RUN dotnet build PlexDiscordBot/PlexDiscordBot.csproj -c $BUILD_CONFIGURATION -o /app/build --no-restore

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish PlexDiscordBot/PlexDiscordBot.csproj -c $BUILD_CONFIGURATION -o /app/publish --no-restore /p:UseAppHost=false

FROM base AS final
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "PlexDiscordBot.dll"]
