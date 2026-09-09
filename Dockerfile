FROM mcr.microsoft.com/dotnet/runtime:8.0-bookworm-slim AS base
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg libopus0 libsodium23 ca-certificates \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
USER $APP_UID

FROM mcr.microsoft.com/dotnet/sdk:8.0-bookworm-slim AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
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
