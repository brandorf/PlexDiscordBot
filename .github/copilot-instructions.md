# PlexDiscordBot - Repo Notes

Project memory for AI assistants. Keep this current when architecture or hard-won findings change.

## What this is

A .NET 8 Discord music bot that streams from a Plex music library. It also plays YouTube links/searches by resolving them with yt-dlp (`YtDlpClient`, `/youtube`, `/play <url>`) at play time. It does not download media and does not need direct filesystem access; it plays stream URLs through FFmpeg into a Discord voice channel. Tracks with `PlexTrack.SourceUrl` set are YouTube tracks whose `StreamUrl` is resolved just before FFmpeg starts.

Application: `PlexDiscordBot/PlexDiscordBot.csproj`; regression tests: `PlexDiscordBot.Tests/PlexDiscordBot.Tests.csproj` (xUnit/Moq, no live credentials). Solution: `PlexDiscordBot.sln`. Deployed as a Docker container (content root `/app`).

## Architecture

- `Program.cs` - host bootstrap, `BotOptions` binding with data annotation validation, `DiscordSocketClient` singleton, `PlexClient` typed `HttpClient`.
- `DiscordBotService.cs` - `BackgroundService`. All Discord event handling, prefix and slash command dispatch, help text, `?cleanup`.
- `PlaybackManager.cs` - one `GuildPlayer` per guild, with creation and teardown coordinated under a manager lock. Enqueues are rejected while leaving. `ConcurrentQueue<QueuedTrack>`, `SemaphoreSlim` queue signal, `AsyncPauseGate`, a single cached `IAudioClient` reused across tracks, FFmpeg piping s16le PCM into `CreatePCMStream`.
- `PlexClient` - Plex search and stream URL resolution.

Commands: `help`, `play`, `playlist`, `skip`, `pause`, `resume`, `stop`, `leave`, `queue`, `nowplaying`, `cleanup`.

## Critical: patched Discord.Net dependency

**Do not "fix" the `3.20.1-davefix` package reference by pointing it back at the released version.** It will break voice playback.

The repo references a locally built Discord.Net restored from `local-packages/` via `nuget.config`. The `.nupkg` files are committed intentionally so a fresh clone and CI can build.

Root cause ([discord-net/Discord.Net#3281](https://github.com/discord-net/Discord.Net/issues/3281)): `DaveSessionManager` passed `_decryptors.Keys` to libdave as the recognized-user set, but decryptors are only created for remote users (from the `ClientConnect` and `Speaking` voice opcodes), never for the bot itself. libdave rejected the bot's own MLS add proposal with `Unexpected user ID in add proposal`, the MLS group never established, every frame failed to decrypt (`Malformed Frame`), and the churn ended in gateway close 4021 rate limiting.

The patch adds the current user to the set passed to `ProcessProposals` and `ProcessWelcome`. Source lives at `D:\LocalGit\Discord.Net`. The higher-bitrate work uses branch `feature/boosted-voice-bitrates`, based on `dev`; prior DAVE fixes remain separate uncommitted changes and must not accidentally be included in the bitrate PR.

A second, unrelated upstream bug is patched in the same packages. Discord sends `VOICE_SERVER_UPDATE` with a **null endpoint** when it is reallocating the voice server, and the client is expected to wait for a follow-up event carrying the real endpoint. Discord.Net passed it straight through, so `AudioClient` built `wss://?v=8` and threw `UriFormatException: Invalid URI: The hostname could not be parsed`, which surfaced to us as a voice connect `TimeoutException`. The guard lives in `DiscordSocketClient.EventHandling.cs` (`VOICE_SERVER_UPDATE` case), with a defensive check in `AudioClient.OnConnectingAsync`.

Rebuild after changing that source:

```
dotnet pack <project> -c Release -p:Version=3.20.1-davefix -p:PackageVersion=3.20.1-davefix -p:VersionSuffix=davefix -o <repo>/PlexDiscordBot/local-packages
```

Because the version string does not change between rebuilds, clear the cached copies or the old assemblies will be restored:

```
Remove-Item "$env:USERPROFILE\.nuget\packages\discord.net*\3.20.1-davefix" -Recurse -Force
```

The `Discord.Net` metapackage is built from a nuspec; substitute `$suffix$` manually, since `-p:NuspecProperties` did not apply reliably from pwsh.

When the fix ships upstream: delete `local-packages/` and `nuget.config`, reference the official version, and drop the README section.

## Hard-won findings

- **DAVE/E2EE is mandatory for Discord voice.** `EnableVoiceDaveEncryption = false` gets close 4017 `"E2EE/DAVE protocol required"`. This was tested and confirmed; do not disable it. Configuration cannot work around the MLS bug in either direction.
- **Never await long work in a Discord.Net gateway handler.** Doing so triggers `A MessageReceived handler is blocking the gateway task` then `GatewayReconnectException`, causing rapid disconnect/reconnect loops. All four handlers dispatch through `RunDetached`, which fires and forgets on `Task.Run` with a try/catch that logs. Keep new handlers on that pattern.
- **Voice session churn trips gateway close 4021** (rate limited), which persists for minutes. Avoid tight reconnect loops.
- Caching and reusing one `IAudioClient` across tracks is correct and was never the source of voice problems.
- The local encoder accepts up to 384,000 bps. Each track explicitly selects `IVoiceChannel.Bitrate` (not `IGuild.MaxBitrate`), capped at 384,000; channel-setting changes apply on the next track. Native Opus tone/noise checks at 64/128/256/384 kbps passed with full and split 20 ms PCM frames; the largest observed packet was 1,276 bytes, within the existing 1,500-byte pre-DAVE buffer. Live boosted-channel playback still needs validation.
- Native libdave output is separate from `DiscordSocketClient.Log`. Register `Dave.SetLogSink`; the severity enum is in `Discord.LibDave.Binding`. Keep warnings/errors, demote routine silence messages, and never let exceptions cross the native callback boundary.
- `RunDetached` work is tracked and drained during shutdown. Keep gateway callbacks nonblocking. Discord.Net `ConnectAsync` cannot accept cancellation; keep ownership until it completes, then honor track cancellation before announcing/streaming.
- Search tries every artist/title boundary for up to 16 words, paginates candidates, limits concurrent searches to two, and has a 30-second overall deadline. Failed/incomplete pagination must not lead to auto-play. Validate against live Plex before claiming universal server compatibility.
- FFmpeg stderr can contain authenticated URLs. Redact credentials before logging it; process arguments still contain the stream URL.
- Bots can always delete their own messages, but need Manage Messages for anyone else's; missing it surfaces as error 50013. Bulk delete only works on messages under 14 days old, so `?cleanup` falls back to individual deletes.
- Builds attempted while the VS debugger is attached return a hot reload advisory instead of compile output. Detach before trusting a build result.
- Em dashes and other non-ASCII characters have corrupted to `\uFFFD` during string replacements in this repo. Use ASCII in source edits.

## Docker

Multi-stage. A `libdave` stage downloads the native library (`LIBDAVE_VERSION=v1.2.0`, amd64/arm64 aware) from the discord/libdave releases. It is installed in the **base** stage, not final, so Visual Studio Fast Mode debug containers get it too; Fast Mode bind-mounts over `/app`, so nothing needed at runtime may live there. Both `libdave.so` and an extensionless `libdave` symlink are provided in `/usr/local/lib` because Discord.Net P/Invokes the extensionless name.

The build stage copies `nuget.config` and `local-packages/` before `dotnet restore`.

Verify an image has what it needs:

```
docker run --rm --entrypoint /bin/sh <image> -c "ls -la /app/Discord.Net.WebSocket.dll /usr/local/lib/libdave*"
```

## Conventions

- Primary constructor injection for services.
- `TreatWarningsAsErrors` is on in the Discord.Net source; keep patched code warning clean.
- Prefer minimal, targeted edits; match surrounding style and comment sparingly.
- Configuration via env vars: `DISCORD_TOKEN`, `DISCORD_GUILD_ID`, `COMMAND_PREFIX`, `PLEX_BASE_URL`, `PLEX_TOKEN`, `PLEX_MUSIC_SECTION_ID`. `.env` and `PlexDiscordBot/botsettings.json` are git and Docker ignored.
