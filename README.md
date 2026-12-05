# Plex Discord Bot

A .NET 8 Discord music bot that searches a Plex music library (or plays YouTube links and searches) and streams tracks into Discord voice through FFmpeg.

The bot uses Plex for search and media access, so the Plex library does not need to be mounted into the bot container. Playback queues and voice connections are isolated per Discord server.

## How it works

1. A Discord user joins a voice channel.
2. The user runs `?play <song, artist, or album>` or the native `/play` command in a server text channel.
3. The bot searches Plex and selects the best playable track returned by Plex.
4. Plex supplies the media stream, FFmpeg converts it to Discord-compatible audio, and the bot joins the user's voice channel.
5. Additional play requests are added to that Discord server's queue.

The bot does not download from YouTube or require direct access to the media files on the Plex host.

## Prerequisites

- A Discord application with a bot user
- A Plex server containing a music library
- A Plex authentication token with access to that library
- Docker with Docker Compose for the recommended deployment method
- Network access from the bot container to both Plex and Discord

For local development without Docker, install the .NET 8 SDK, FFmpeg, and (for YouTube playback) [yt-dlp](https://github.com/yt-dlp/yt-dlp) on your `PATH` or via `YT_DLP_PATH`. The Docker image bundles a pinned yt-dlp release (`YTDLP_VERSION` build argument); rebuild with a newer version if YouTube changes break extraction.

## Patched Discord.Net dependency

This project does not use the released `Discord.Net` package. It references `3.20.1-davefix`, a locally built package restored from the `local-packages/` folder via `nuget.config`.

Discord requires the DAVE end-to-end encryption protocol for voice connections; a client that opts out is rejected with close code 4017. However, Discord.Net 3.20.1 cannot complete the DAVE handshake ([discord-net/Discord.Net#3281](https://github.com/discord-net/Discord.Net/issues/3281)). `DaveSessionManager` passed only remote users to libdave as the recognized-user set, because decryptors are never created for the bot itself. libdave then rejected the bot's own MLS add proposal with `Unexpected user ID in add proposal`, leaving the group unestablished and producing a continuous stream of malformed frames until Discord rate limited the voice session.

The patch adds the current user to the recognized-user set passed to `ProcessProposals` and `ProcessWelcome`.

The local build also preserves the null voice-endpoint guard and raises the Opus encoder's accepted bitrate ceiling to 384,000 bits/sec. Higher-bitrate source changes are on `feature/boosted-voice-bitrates` in the separate Discord.Net checkout; keep them separate from the existing DAVE fixes when preparing an upstream PR.

To rebuild the packages after changing the Discord.Net source:

```
dotnet pack <project> -c Release -p:Version=3.20.1-davefix -p:PackageVersion=3.20.1-davefix -p:VersionSuffix=davefix -o <path-to>/PlexDiscordBot/local-packages
```

When rebuilding the same package version, remove its cached copy from the NuGet global packages folder before restoring. Otherwise the bot may continue using the previous DLL. Once all required fixes ship upstream, delete `local-packages/` and `nuget.config` and reference the official package version instead.

## Discord setup

1. Create an application in the Discord Developer Portal.
2. Open the application's **Bot** page and create a bot user.
3. Select **Reset Token**, copy the generated bot token, and store it as `DISCORD_TOKEN`. Discord only displays the complete token when it is generated or reset. Never commit this token.
4. In **OAuth2 > URL Generator**, select the `bot` and `applications.commands` scopes.
5. Grant these bot permissions:
   - View Channels
   - Send Messages
   - Embed Links
   - Read Message History
   - Manage Messages
   - Connect
   - Speak
6. Open the generated URL and invite the bot to the desired Discord server.

### Permissions used by the bot

| Permission | Why it is needed |
| --- | --- |
| View Channels | See the text and voice channels it operates in |
| Send Messages | Reply to commands and post playback status |
| Embed Links | Render track and queue responses |
| Read Message History | Read past messages so `?cleanup` can find them |
| Manage Messages | Delete other users' bot commands during `?cleanup` |
| Connect | Join the requesting user's voice channel |
| Speak | Stream audio into the voice channel |

Without **Manage Messages**, `?cleanup` can only delete the bot's own messages; Discord rejects the other deletions with error `50013: Missing Permissions`. Both **Manage Messages** and **Read Message History** must also be allowed by any channel-level permission overrides in the server.

### Enable the Message Content intent

Configurable prefix commands such as `?play` and `?help` require Discord's privileged Message Content intent:

1. Open the application in the Discord Developer Portal.
2. Open the **Bot** page.
3. Find **Privileged Gateway Intents**.
4. Enable **Message Content Intent**.
5. Save the changes.

The bot also uses the Guilds, Guild Messages, and Guild Voice States intents.

### Find the Discord guild ID

The guild ID is the numeric ID of the Discord server where the bot will be tested:

1. Open Discord and go to **User Settings > Advanced**.
2. Enable **Developer Mode**.
3. Right-click the desired server's icon.
4. Select **Copy Server ID**.
5. Store the copied value as `DISCORD_GUILD_ID`.

The guild ID is optional but recommended during development. Guild commands normally appear within seconds. If it is omitted, commands are registered globally and Discord may take up to one hour to publish them.

## Plex setup

The bot needs a Plex URL and authentication token:

- `PLEX_BASE_URL` must be reachable from inside the bot container and normally includes port `32400`.
- `PLEX_TOKEN` must belong to a Plex account that can access the music library.
- `PLEX_MUSIC_SECTION_ID` is optional but recommended when the server contains multiple libraries.

### Choose the Plex base URL

The URL must be reachable from the environment running the bot:

- Plex on the same Windows machine as Docker Desktop: `http://host.docker.internal:32400`
- Plex on another machine: use its LAN address, such as `http://192.168.1.20:32400`
- Bot running directly on the Plex machine without Docker: `http://localhost:32400`

Do not use `localhost` from a Docker container because it refers to the container itself, not the host running Plex.

### Find the Plex token

The bot uses a Plex authentication token rather than a Plex username and password:

1. Sign in to Plex Web and select media hosted by the target Plex server.
2. Open the item's **More** menu and select **Get Info**.
3. Select **View XML**.
4. In the XML page URL, find the `X-Plex-Token` query parameter.
5. Copy only the value after `X-Plex-Token=` and store it as `PLEX_TOKEN`.

For example, if the URL ends with `X-Plex-Token=abcdefghijk`, the token is `abcdefghijk`.

### Find the Plex music section ID

After obtaining the token, open the following URL using an address that is reachable from the browser:

    http://your-plex-server:32400/library/sections?X-Plex-Token=your-token

Find the `Directory` element for the music library. It will resemble:

    <Directory key="4" type="artist" title="Music" />

The value of `key` is the music section ID. In this example, set `PLEX_MUSIC_SECTION_ID=4`. Select the entry whose `type` is `artist`; movie and television libraries use different types.

Treat the Plex token as a password. Do not place it in `compose.yaml`, source control, screenshots, or support logs.

## Configuration

Configuration can come from environment variables or the local `PlexDiscordBot/botsettings.json` file. Environment variables take precedence when both sources specify a value.

The repository contains two JSON files for local development:

- `PlexDiscordBot/botsettings.example.json` is a committed example containing safe placeholder values.
- `PlexDiscordBot/botsettings.json` is the live, Git-ignored file where local tokens can be entered.

Edit `PlexDiscordBot/botsettings.json` for local testing:

    {
      "DiscordToken": "your-discord-bot-token",
      "DiscordGuildId": 123456789012345678,
      "PlexBaseUrl": "http://192.168.1.20:32400",
      "PlexToken": "your-plex-token",
      "PlexMusicSectionId": "4",
      "CommandPrefix": "?",
      "FfmpegPath": "ffmpeg",
      "YtDlpPath": "yt-dlp",
    "VolumePercent": 50,
    "AudioNormalization": "Off"
    }

Use `null` for optional settings such as `DiscordGuildId` and `PlexMusicSectionId` when they are not needed. Never enter real credentials in `botsettings.example.json`.

For Docker Compose, copy `.env.example` to `.env` and configure these values:

| Variable | Required | Description |
| --- | --- | --- |
| `DISCORD_TOKEN` | Yes | Discord bot token from the Developer Portal |
| `DISCORD_GUILD_ID` | No | Test server ID for immediate guild command registration |
| `PLEX_BASE_URL` | Yes | Plex server URL reachable by the container, such as `http://192.168.1.20:32400` |
| `PLEX_TOKEN` | Yes | Plex authentication token with music-library access |
| `PLEX_MUSIC_SECTION_ID` | No | Numeric key of the Plex music library |
| `COMMAND_PREFIX` | No | Prefix for implicit text commands; defaults to `?` |
| `YT_DLP_PATH` | No | Path to the yt-dlp executable used for YouTube playback; defaults to `yt-dlp` |
| `VOLUME_PERCENT` | No | Output volume from `0` to `100`; defaults to `50`. `0` mutes; `100` preserves the previous source volume. Restart the bot after changing it |
| `AUDIO_NORMALIZATION` | No | Set to `Loudness` to apply one-pass EBU R128 normalization (`-16 LUFS`, `-1.5 dBTP`); defaults to `Off`. It reduces track-to-track variance but can adapt briefly at the start of each track |
| `IDLE_DISCONNECT_SECONDS` | No | Seconds to stay in a voice channel with nothing playing before leaving; defaults to `300`. Set to `0` to stay connected indefinitely |

A complete Docker `.env` file resembles:

    DISCORD_TOKEN=your-discord-bot-token
    DISCORD_GUILD_ID=123456789012345678
    PLEX_BASE_URL=http://host.docker.internal:32400
    PLEX_TOKEN=your-plex-token
    PLEX_MUSIC_SECTION_ID=4
    COMMAND_PREFIX=?
    IDLE_DISCONNECT_SECONDS=300
    VOLUME_PERCENT=50
    AUDIO_NORMALIZATION=Off

Volume scales audio amplitude before Opus encoding; 50% is approximately -6 dB, not necessarily half the perceived loudness. Audio normalization can be enabled with `AUDIO_NORMALIZATION=Loudness` when consistent perceived loudness matters more than preserving each track's original dynamics. It does not change the channel bitrate. These are startup settings, not chat commands. For Compose, recreate the container after editing `.env` with `docker compose up -d`; a plain container restart does not reload its environment.

The live `.env` and `PlexDiscordBot/botsettings.json` files are excluded from Git and the Docker build context. The JSON file is copied into local debug output but is explicitly excluded from publish output.

## Run with Docker Compose

From the repository root, create the environment file:

    cp .env.example .env

On Windows PowerShell, use:

    Copy-Item .env.example .env

Edit `.env`, then build and start the bot:

    docker compose pull
    docker compose up -d

Follow the startup and playback logs:

    docker compose logs -f plex-discord-bot

Stop and remove the container:

    docker compose down

After pulling application updates, pull the new image and restart it:

    docker compose pull
    docker compose up -d

If Plex runs on the same Linux Docker host but outside the Compose network, use the host's LAN address or another address routable from the container. Do not use `localhost`; inside the container, `localhost` refers to the bot container rather than the Plex server.

## Launch with Docker from Visual Studio

1. Install and start Docker Desktop using Linux containers.
2. Fill in the ignored `.env` file at the repository root. The Visual Studio Docker profile uses this file rather than `PlexDiscordBot/botsettings.json`.
3. Open or reload the solution in Visual Studio after restoring NuGet packages.
4. Select `Docker` in the launch-profile dropdown next to the Start button.
5. Start with debugging or without debugging. Visual Studio builds the root `Dockerfile` and starts the container.

The `Dockerfile`, `compose.yaml`, `.dockerignore`, and environment-file templates are linked into the `PlexDiscordBot` project so they appear in Solution Explorer. If the `Docker` profile does not appear immediately after pulling these changes, unload/reload the project or restart Visual Studio.

No container port is published because the bot only makes outbound connections to Plex and Discord. When Plex runs on the same Windows machine as Docker Desktop, use `PLEX_BASE_URL=http://host.docker.internal:32400`.

## Using the bot

Join the voice channel where the bot should play, then use a text channel where the bot has permission to respond.

### Play music

The configurable message-command prefix defaults to `?`. It can be changed with `COMMAND_PREFIX` in `.env` or `CommandPrefix` in `botsettings.json`. Avoid `/` because Discord reserves it for native slash commands.

Message commands accept the search text directly:

    ?play Dreams Fleetwood Mac
    ?play Daft Punk Discovery
    ?play Kind of Blue

Native slash commands remain available, using Discord's required named-option syntax:

    /play query:Dreams Fleetwood Mac
    /play query:Daft Punk Discovery
    /play query:Kind of Blue

When Plex returns one unique high-confidence result, it is queued immediately. For an ambiguous search, the bot displays up to five choices as numbered buttons. Only the user who started the search can select a result, and the choices expire after two minutes.

Artist and title can appear in either order, for example `?play pink floyd sorrow` or `?play sorrow pink floyd`. Searches support up to 16 words, try all artist/title boundaries, and paginate candidate results. At most two searches run at once, with a 30-second total deadline per request. A timeout or a server that repeats pages fails the search rather than auto-playing from incomplete results. Multiple recordings may still require selection. You must remain in voice; selection buttons require the channel where the search completed.

### Play from YouTube

Paste a YouTube link to `play`, or search YouTube with `youtube`:

    ?play https://www.youtube.com/watch?v=dQw4w9WgXcQ
    /play query:https://youtu.be/dQw4w9WgXcQ
    ?youtube never gonna give you up
    /youtube query:never gonna give you up

A URL is queued immediately; a search shows up to five choices as buttons. Only single videos are played (playlist links play just the linked video). Tracks share the same queue as Plex tracks. The bot resolves the YouTube stream just before playback because those URLs expire, and it requires yt-dlp and FFmpeg. Only use this where it complies with YouTube's terms of service.

Long responses are shortened to Discord's 2,000-character limit and marked `[truncated]`.

### Audio quality

Each track uses the voice channel's current configured bitrate as its Opus target, up to 384,000 bits/sec. Set the channel's bitrate slider to the desired level in Discord; server boosts unlock higher settings but do not automatically raise that slider. The bot does not modify channel settings or require Manage Channels.

The selected channel and encoder bitrates are logged once per track. Changes to the channel bitrate, including a boost-related reduction, are picked up when the next track starts; an already running encoder is not retuned mid-track. FFmpeg continues to supply 48 kHz stereo 16-bit PCM in Music mode. Lossless source media avoids an additional lossy source generation, but Discord output remains lossy Opus, not lossless audio. Actual variable-bitrate packet throughput can differ from the target.

### Play Plex playlists

Playlists come from the Plex account associated with `PLEX_TOKEN`. The bot preserves the playlist's Plex order unless shuffle is enabled.

List the available audio playlists with either form:

    ?playlist
    /playlist

Play a playlist with an implicit message query or select its name using slash-command autocomplete:

    ?playlist Road Trip
    /playlist query:Road Trip

Shuffle the playlist before queueing it:

    ?playlist --shuffle Road Trip
    /playlist query:Road Trip shuffle:True

The bot loads all pages of a large Plex playlist before adding its playable tracks to the server queue. Entries that no longer resolve to playable Plex media are skipped. Autocomplete displays up to 25 matching playlist names, but typing part of a name filters across all playlists visible to the configured Plex user.

### Commands

| Command | Behavior |
| --- | --- |
| `/play query:<search>` | Search Plex and play or enqueue the best matching track |
| `/playlist` | List up to 25 Plex audio playlists |
| `/playlist query:<playlist> [shuffle]` | Play or enqueue a Plex playlist, optionally shuffled |
| `/queue` | Show the current track and up to the next 10 queued tracks |
| `/nowplaying` | Show the current track, album, requester, and playback state |
| `/pause` | Pause the current track |
| `/resume` | Resume a paused track |
| `/skip` | Stop the current track and begin the next queued track |
| `/stop` | Stop playback and clear the server's queue while remaining connected |
| `/leave` | Stop playback, clear the queue, and disconnect from voice |

Users must be in a voice channel before running `/play`. Playback controls currently apply to the whole Discord server rather than to an individual user.

### Prefix commands

Every playback command also has a message-command form using the configured prefix:

| Default syntax | Behavior |
| --- | --- |
| `?help` | Send command syntax to the requesting user by DM |
| `?play <search>` | Search Plex without a named `query:` option |
| `?playlist` | List Plex playlists |
| `?playlist <name>` | Play a Plex playlist |
| `?playlist --shuffle <name>` | Shuffle and play a Plex playlist |
| `?queue` / `?nowplaying` | Show queue or playback status |
| `?pause` / `?resume` / `?skip` | Control current playback |
| `?stop` / `?leave` | Clear playback or disconnect |
| `?cleanup` | Delete the bot's messages and prefix commands in the channel |

If Discord privacy settings prevent direct messages, `?help` reports that it could not deliver the DM.

Cleanup inspects the latest 500 messages and recognizes only this bot's command names. Another bot using the same prefix and command names cannot be distinguished. Playback controls and cleanup remain available to all server members; no new moderator-only policy is imposed.

## Run locally

Install FFmpeg and ensure `ffmpeg` is on `PATH` (or set `FFMPEG_PATH`). Native voice playback also requires libdave, Opus, and libsodium matching your OS and architecture, available through the native library search path. DAVE must remain enabled. Docker is recommended because the image installs these dependencies. Copy `PlexDiscordBot/botsettings.example.json` to `PlexDiscordBot/botsettings.json`, fill it in, then run:

    dotnet run --project PlexDiscordBot

Environment variables can override individual JSON settings. On PowerShell, an environment-only development session is:

    $env:DISCORD_TOKEN = "your-discord-token"
    $env:DISCORD_GUILD_ID = "your-test-server-id"
    $env:PLEX_BASE_URL = "http://192.168.1.20:32400"
    $env:PLEX_TOKEN = "your-plex-token"
    $env:PLEX_MUSIC_SECTION_ID = "4"
    dotnet run --project PlexDiscordBot

## Regression tests

Run `dotnet test PlexDiscordBot.sln`. Tests use simulated Plex HTTP responses and mocked Discord connections; they do not require tokens, native voice libraries, or a running Plex server. Live voice playback, native logging, and server-specific search pagination still require a deployment smoke test.

## Troubleshooting

### Commands do not appear

- Confirm the bot was invited with the `applications.commands` scope.
- Set `DISCORD_GUILD_ID` during testing and restart the container.
- Check `docker compose logs -f plex-discord-bot` for command registration errors.
- Global commands may take up to one hour to appear.

### The bot cannot find music

- Confirm the token's Plex account can browse the music library.
- Verify `PLEX_MUSIC_SECTION_ID` identifies a music library rather than a movie or TV library.
- Test whether `PLEX_BASE_URL` is reachable from the Docker host and container network.

### A Plex playlist does not appear

- Confirm the playlist belongs to the Plex user associated with `PLEX_TOKEN`.
- Confirm it is an audio playlist rather than a video playlist.
- Wait up to one minute for the bot's playlist-name cache to refresh, or restart the bot.
- Start typing part of its name in `/playlist query:`; bare `/playlist` only displays the first 25 playlists.

### The bot joins but playback fails

- Ensure the bot has Connect and Speak permissions in the voice channel.
- Check the logs for Plex HTTP errors or FFmpeg failures.
- Confirm Plex permits playback for the account associated with `PLEX_TOKEN`.
- Verify firewalls allow the container to reach Plex and Discord.

### The container exits immediately

- Run `docker compose logs plex-discord-bot`.
- Confirm all required `.env` values are present and do not contain placeholder text.
- Confirm `PLEX_BASE_URL` is a complete HTTP or HTTPS URL.

## Security notes

- Never commit `.env`, Discord tokens, or Plex tokens.
- Rotate a token immediately if it is exposed.
- Give the bot only the Discord permissions it requires.
- Use a dedicated Plex account with access limited to the intended music library when practical.
