using Discord;
using Discord.WebSocket;
using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace PlexDiscordBot;

internal sealed class DiscordBotService(
    DiscordSocketClient client,
    PlexClient plexClient,
    YtDlpClient ytDlpClient,
    PlaybackManager playbackManager,
    IOptions<BotOptions> options,
    ILogger<DiscordBotService> logger) : BackgroundService
{
    private readonly BotOptions _options = options.Value;
    private readonly ConcurrentDictionary<string, PendingTrackSelection> _pendingSelections = new();
    private int _commandsRegistered;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _handlersLock = new();
    private readonly HashSet<Task> _handlers = new();

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (Discord.LibDave.Dave.CheckAvailability())
        {
            Discord.LibDave.Dave.SetLogSink((severity, file, line, message) =>
            {
                try
                {
                    var level = severity switch
                    {
                        Discord.LibDave.Binding.LoggingSeverity.Error => LogLevel.Error,
                        Discord.LibDave.Binding.LoggingSeverity.Warning => LogLevel.Warning,
                        Discord.LibDave.Binding.LoggingSeverity.Info => LogLevel.Debug,
                        _ => LogLevel.Trace
                    };
                    if (level < LogLevel.Warning && message.Contains("skipping silence", StringComparison.OrdinalIgnoreCase))
                    {
                        level = LogLevel.Trace;
                    }
                    logger.Log(level, "libdave {File}:{Line}: {Message}", file, line, message);
                }
                catch
                {
                    // Exceptions must never cross the native callback boundary.
                }
            });
        }
        else
        {
            logger.LogWarning("Native libdave is unavailable; voice playback requires it. Use the Docker deployment or install the native dependencies.");
        }
        client.Log += OnDiscordLogAsync;
        client.Ready += OnReadyAsync;
        client.SlashCommandExecuted += OnSlashCommandExecutedAsync;
        client.AutocompleteExecuted += OnAutocompleteExecutedAsync;
        client.MessageReceived += OnMessageReceivedAsync;
        client.ButtonExecuted += OnButtonExecutedAsync;

        await client.LoginAsync(TokenType.Bot, _options.DiscordToken);
        await client.StartAsync();
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        client.Ready -= OnReadyAsync;
        client.SlashCommandExecuted -= OnSlashCommandExecutedAsync;
        client.AutocompleteExecuted -= OnAutocompleteExecutedAsync;
        client.MessageReceived -= OnMessageReceivedAsync;
        client.ButtonExecuted -= OnButtonExecutedAsync;
        Task[] handlers;
        lock (_handlersLock)
        {
            _shutdown.Cancel();
            handlers = _handlers.ToArray();
        }
        try
        {
            await Task.WhenAll(handlers).WaitAsync(cancellationToken);
        }
        finally
        {
            try
            {
                await playbackManager.DisposeAsync();
            }
            finally
            {
                await client.StopAsync();
                await client.LogoutAsync();
                client.Log -= OnDiscordLogAsync;
                if (Discord.LibDave.Dave.CheckAvailability())
                {
                    Discord.LibDave.Dave.SetLogSink((_, _, _, _) => { });
                }
                await base.StopAsync(cancellationToken);
            }
        }
    }

    private Task OnDiscordLogAsync(LogMessage message)
    {
        var level = message.Severity switch
        {
            LogSeverity.Critical => LogLevel.Critical,
            LogSeverity.Error => LogLevel.Error,
            LogSeverity.Warning => LogLevel.Warning,
            LogSeverity.Info => LogLevel.Information,
            LogSeverity.Verbose => LogLevel.Trace,
            LogSeverity.Debug => LogLevel.Debug,
            _ => LogLevel.Information
        };
        logger.Log(level, message.Exception, "Discord [{Source}]: {Message}", message.Source, message.Message);
        return Task.CompletedTask;
    }

    private Task OnMessageReceivedAsync(SocketMessage socketMessage) =>
        RunDetached(() => HandleMessageReceivedAsync(socketMessage), nameof(OnMessageReceivedAsync));

    private Task RunDetached(Func<Task> work, string handlerName)
    {
        lock (_handlersLock)
        {
            if (_shutdown.IsCancellationRequested)
            {
                return Task.CompletedTask;
            }
            var task = Task.Run(async () =>
            {
                try
                {
                    await work();
                }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
                {
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Handler {HandlerName} failed", handlerName);
                }
            });
            _handlers.Add(task);
            _ = task.ContinueWith(completed =>
            {
                lock (_handlersLock)
                {
                    _handlers.Remove(completed);
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        return Task.CompletedTask;
    }

    private async Task HandleMessageReceivedAsync(SocketMessage socketMessage)
    {
        if (socketMessage is not SocketUserMessage message
            || message.Author.IsBot
            || message.Channel is not SocketTextChannel textChannel
            || !message.Content.StartsWith(_options.CommandPrefix, StringComparison.Ordinal))
        {
            return;
        }

        var input = message.Content[_options.CommandPrefix.Length..].Trim();
        if (input.Length == 0)
        {
            return;
        }

        var separator = input.IndexOf(' ');
        var commandName = (separator < 0 ? input : input[..separator]).ToLowerInvariant();
        var arguments = separator < 0 ? string.Empty : input[(separator + 1)..].Trim();
        var user = textChannel.Guild.GetUser(message.Author.Id);

        try
        {
            switch (commandName)
            {
                case "help":
                    await SendHelpAsync(message.Author, message.Channel);
                    break;
                case "play":
                    await HandleMessagePlayAsync(message, user, arguments);
                    break;
                case "youtube":
                    await HandleMessagePlayAsync(message, user, arguments, youtubeOnly: true);
                    break;
                case "playlist":
                    await HandleMessagePlaylistAsync(message, user, arguments);
                    break;
                case "skip":
                    await message.Channel.SendMessageAsync(playbackManager.Skip(textChannel.Guild.Id)
                        ? "Skipped the current track."
                        : "Nothing is playing.");
                    break;
                case "pause":
                    await message.Channel.SendMessageAsync(playbackManager.Pause(textChannel.Guild.Id)
                        ? "Playback paused."
                        : "Playback is not active or is already paused.");
                    break;
                case "resume":
                    await message.Channel.SendMessageAsync(playbackManager.Resume(textChannel.Guild.Id)
                        ? "Playback resumed."
                        : "Playback is not paused.");
                    break;
                case "stop":
                    await message.Channel.SendMessageAsync(playbackManager.Stop(textChannel.Guild.Id)
                        ? "Playback stopped and the queue was cleared."
                        : "Nothing is playing or queued.");
                    break;
                case "leave":
                    await message.Channel.SendMessageAsync(await playbackManager.LeaveAsync(textChannel.Guild.Id)
                        ? "Disconnected and cleared the queue."
                        : "The bot is not connected.");
                    break;
                case "queue":
                    await message.Channel.SendMessageAsync(FormatQueue(textChannel.Guild.Id));
                    break;
                case "nowplaying":
                    await message.Channel.SendMessageAsync(FormatNowPlaying(textChannel.Guild.Id));
                    break;
                case "cleanup":
                    await HandleMessageCleanupAsync(message, textChannel);
                    break;
            }
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Message command {CommandName} failed", commandName);
            await message.Channel.SendMessageAsync("The command failed. Check the bot logs for details.");
        }
    }

    private async Task SendHelpAsync(IUser user, IMessageChannel sourceChannel)
    {
        var prefix = _options.CommandPrefix;
        var help = $"""
            **Plex music bot commands**
            `{prefix}play <song, artist, or album>` - search Plex (a YouTube URL plays from YouTube)
            `{prefix}youtube <search or URL>` - search YouTube
            `{prefix}playlist` - list Plex playlists
            `{prefix}playlist <name>` - play a Plex playlist
            `{prefix}playlist --shuffle <name>` - shuffle and play a playlist
            `{prefix}queue` - show the queue
            `{prefix}nowplaying` - show the current track
            `{prefix}pause` / `{prefix}resume` - pause or resume
            `{prefix}skip` - skip the current track
            `{prefix}stop` - stop and clear the queue
            `{prefix}leave` - disconnect the bot
            `{prefix}cleanup` - delete the bot's messages in the channel
            """;

        try
        {
            await user.SendMessageAsync(help);
            await sourceChannel.SendMessageAsync($"{user.Mention}, command help was sent by DM.");
        }
        catch (Discord.Net.HttpException)
        {
            await sourceChannel.SendMessageAsync($"{user.Mention}, I could not send a DM. Check your server privacy settings.");
        }
    }

    private async Task HandleMessageCleanupAsync(SocketUserMessage message, SocketTextChannel channel)
    {
        var botId = client.CurrentUser.Id;
        var botUser = channel.Guild.GetUser(botId);
        var permissions = botUser?.GetPermissions(channel) ?? default;

        if (!permissions.ReadMessageHistory)
        {
            await channel.SendMessageAsync("I need the **Read Message History** permission in this channel to clean up.");
            return;
        }

        var deleted = 0;
        var skippedForPermissions = 0;

        try
        {
            var requestOptions = new RequestOptions { CancelToken = _shutdown.Token };
            var messages = await channel.GetMessagesAsync(500, options: requestOptions).FlattenAsync();
            var targets = messages
                .Where(m => m.Id != message.Id && (m.Author.Id == botId || IsBotCommandMessage(m)))
                .ToList();

            if (!permissions.ManageMessages && targets.Any(m => m.Author.Id != botId))
            {
                skippedForPermissions = targets.Count(m => m.Author.Id != botId);
                targets.RemoveAll(m => m.Author.Id != botId);
            }

            var bulkCutoff = DateTimeOffset.UtcNow.AddDays(-14).AddMinutes(1);
            var bulk = targets.Where(m => m.CreatedAt > bulkCutoff).ToList();
            var individual = targets.Where(m => m.CreatedAt <= bulkCutoff).ToList();

            if (permissions.ManageMessages && bulk.Count > 1)
            {
                foreach (var batch in bulk.Chunk(100))
                {
                    try
                    {
                        await channel.DeleteMessagesAsync(batch, requestOptions);
                        deleted += batch.Length;
                    }
                    catch (Discord.Net.HttpException exception)
                    {
                        logger.LogWarning(exception, "Bulk delete failed in channel {ChannelId}", channel.Id);
                        individual.AddRange(batch);
                    }
                }
            }
            else
            {
                individual.AddRange(bulk);
            }

            foreach (var candidate in individual)
            {
                try
                {
                    await candidate.DeleteAsync(requestOptions);
                    deleted++;
                }
                catch (Discord.Net.HttpException exception)
                {
                    logger.LogWarning(exception, "Failed to delete message {MessageId}", candidate.Id);
                }
            }
        }
        catch (Discord.Net.HttpException exception)
        {
            logger.LogError(exception, "Cleanup failed in channel {ChannelId}", channel.Id);
            await channel.SendMessageAsync("I could not read this channel's history. Check my permissions.");
            return;
        }

        var summary = deleted == 0
            ? "No bot messages or commands were found to clean up."
            : $"Cleaned up {deleted} message(s).";

        if (skippedForPermissions > 0)
        {
            summary += $" Skipped {skippedForPermissions} user command(s) - I need the **Manage Messages** permission to delete other users' messages.";
        }

        var notice = await channel.SendMessageAsync(summary);

        await Task.Delay(TimeSpan.FromSeconds(5), _shutdown.Token);

        try
        {
            await notice.DeleteAsync();
            await message.DeleteAsync();
        }
        catch (Discord.Net.HttpException)
        {
        }
    }

    private bool IsBotCommandMessage(IMessage message) =>
        IsKnownCommand(message.Content, _options.CommandPrefix);

    internal static bool IsKnownCommand(string content, string prefix)
    {
        if (!content.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }
        var command = content[prefix.Length..].Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return command?.ToLowerInvariant() is "help" or "play" or "youtube" or "playlist" or "skip" or "pause"
            or "resume" or "stop" or "leave" or "queue" or "nowplaying" or "cleanup";
    }

    private Task OnReadyAsync()
    {
        if (Interlocked.Exchange(ref _commandsRegistered, 1) != 0)
        {
            return Task.CompletedTask;
        }

        return RunDetached(RegisterCommandsAsync, nameof(OnReadyAsync));
    }

    private async Task RegisterCommandsAsync()
    {
        try
        {
            var commands = BuildCommands();
            if (_options.DiscordGuildId is { } guildId)
            {
                var guild = client.GetGuild(guildId)
                    ?? throw new InvalidOperationException($"The bot is not a member of configured guild {guildId}.");

                foreach (var command in commands)
                {
                    await guild.CreateApplicationCommandAsync(command);
                }

                logger.LogInformation("Registered commands in guild {GuildId}", guildId);
            }
            else
            {
                foreach (var command in commands)
                {
                    await client.CreateGlobalApplicationCommandAsync(command);
                }

                logger.LogInformation("Registered global commands; Discord may take up to one hour to publish them");
            }

            await client.SetGameAsync("music from Plex", type: ActivityType.Listening);
        }
        catch (Exception exception)
        {
            Interlocked.Exchange(ref _commandsRegistered, 0);
            logger.LogError(exception, "Could not register Discord application commands");
        }
    }

    private Task OnSlashCommandExecutedAsync(SocketSlashCommand command) =>
        RunDetached(() => HandleSlashCommandExecutedAsync(command), nameof(OnSlashCommandExecutedAsync));

    private async Task HandleSlashCommandExecutedAsync(SocketSlashCommand command)
    {
        try
        {
            switch (command.CommandName)
            {
                case "play":
                    await HandlePlayAsync(command);
                    break;
                case "youtube":
                    await HandlePlayAsync(command, youtubeOnly: true);
                    break;
                case "skip":
                    await RespondAsync(command, playbackManager.Skip(GetGuildId(command))
                        ? "Skipped the current track."
                        : "Nothing is playing.");
                    break;
                case "pause":
                    await RespondAsync(command, playbackManager.Pause(GetGuildId(command))
                        ? "Playback paused."
                        : "Playback is not active or is already paused.");
                    break;
                case "resume":
                    await RespondAsync(command, playbackManager.Resume(GetGuildId(command))
                        ? "Playback resumed."
                        : "Playback is not paused.");
                    break;
                case "stop":
                    await RespondAsync(command, playbackManager.Stop(GetGuildId(command))
                        ? "Playback stopped and the queue was cleared."
                        : "Nothing is playing or queued.");
                    break;
                case "leave":
                    await command.DeferAsync();
                    var left = await playbackManager.LeaveAsync(GetGuildId(command));
                    await command.ModifyOriginalResponseAsync(message => message.Content = left
                        ? "Disconnected and cleared the queue." : "The bot is not connected.");
                    break;
                case "nowplaying":
                    await HandleNowPlayingAsync(command);
                    break;
                case "queue":
                    await HandleQueueAsync(command);
                    break;
                case "playlist":
                    await HandlePlaylistAsync(command);
                    break;
            }
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Command {CommandName} failed", command.CommandName);
            if (command.HasResponded)
            {
                await command.ModifyOriginalResponseAsync(message =>
                    message.Content = "The command failed. Check the bot logs for details.");
            }
            else
            {
                await command.RespondAsync("The command failed. Check the bot logs for details.", ephemeral: true);
            }
        }
    }

    private Task OnAutocompleteExecutedAsync(SocketAutocompleteInteraction interaction) =>
        RunDetached(() => HandleAutocompleteExecutedAsync(interaction), nameof(OnAutocompleteExecutedAsync));

    private async Task HandleAutocompleteExecutedAsync(SocketAutocompleteInteraction interaction)
    {
        if (interaction.Data.CommandName != "playlist" || interaction.Data.Current.Name != "query")
        {
            await interaction.RespondAsync([]);
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2.5));
            var playlists = await plexClient.GetAudioPlaylistsAsync(timeout.Token);
            var query = interaction.Data.Current.Value?.ToString() ?? string.Empty;
            var results = playlists
                .Where(playlist => playlist.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Take(25)
                .Select(playlist => new AutocompleteResult(
                    Truncate($"{playlist.Title} ({playlist.TrackCount} tracks)", 100),
                    playlist.RatingKey));
            await interaction.RespondAsync(results);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not load Plex playlists for autocomplete");
            await interaction.RespondAsync([]);
        }
    }

    private async Task HandlePlayAsync(SocketSlashCommand command, bool youtubeOnly = false)
    {
        if (command.User is not SocketGuildUser user || user.VoiceChannel is null)
        {
            await command.RespondAsync("Join a voice channel before using `/play`.", ephemeral: true);
            return;
        }

        var query = command.Data.Options.First(option => option.Name == "query").Value?.ToString();
        if (string.IsNullOrWhiteSpace(query))
        {
            await command.RespondAsync("Provide a song or artist to search for.", ephemeral: true);
            return;
        }

        await command.DeferAsync();
        await SearchAndRespondAsync(
            query,
            user,
            command.Channel,
            async (content, components) => await command.ModifyOriginalResponseAsync(message =>
            {
                message.Content = SafeText.Message(content);
                message.Components = components;
            }),
            youtubeOnly);
    }

    private async Task HandleMessagePlayAsync(SocketUserMessage message, SocketGuildUser user, string query, bool youtubeOnly = false)
    {
        if (user.VoiceChannel is null)
        {
            await message.Channel.SendMessageAsync("Join a voice channel before using the play command.");
            return;
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            await message.Channel.SendMessageAsync($"Usage: `{_options.CommandPrefix}{(youtubeOnly ? "youtube <search or URL>" : "play <song, artist, album, or YouTube URL>")}`");
            return;
        }

        await SearchAndRespondAsync(
            query,
            user,
            message.Channel,
            async (content, components) => await message.Channel.SendMessageAsync(SafeText.Message(content), components: components, allowedMentions: AllowedMentions.None),
            youtubeOnly);
    }

    private async Task SearchAndRespondAsync(
        string query,
        SocketGuildUser user,
        IMessageChannel channel,
        Func<string, MessageComponent?, Task> respondAsync,
        bool youtubeOnly = false)
    {
        IReadOnlyList<PlexTrackMatch> matches;
        var isYouTubeUrl = YtDlpClient.TryParseYouTubeUrl(query, out var youtubeUrl);
        if (youtubeOnly || isYouTubeUrl)
        {
            try
            {
                var tracks = isYouTubeUrl
                    ? (await ytDlpClient.GetTrackAsync(youtubeUrl!, _shutdown.Token)) is { } single ? [single] : []
                    : await ytDlpClient.SearchAsync(query, _shutdown.Token);
                matches = tracks.Select(track => new PlexTrackMatch(track, isYouTubeUrl ? 1.0 : 0.0)).ToArray();
            }
            catch (Exception exception) when (exception is InvalidOperationException or TimeoutException)
            {
                logger.LogWarning(exception, "YouTube lookup failed for {Query}", query);
                await respondAsync("YouTube lookup failed. Check the bot logs and that yt-dlp is installed.", null);
                return;
            }
        }
        else
        {
            matches = await plexClient.SearchTracksAsync(query, _shutdown.Token);
        }

        var voiceChannel = user.VoiceChannel;
        if (voiceChannel is null)
        {
            await respondAsync("Join a voice channel before choosing music.", null);
            return;
        }
        if (matches.Count == 0)
        {
            await respondAsync(youtubeOnly || isYouTubeUrl ? $"No YouTube video matched `{query}`." : $"No playable Plex track matched `{query}`.", null);
            return;
        }

        if (matches[0].Confidence >= 0.93 && matches.Count(match => match.Confidence >= 0.93) == 1)
        {
            var track = matches[0].Track;
            var result = playbackManager.Enqueue(
                user.Guild.Id,
                voiceChannel,
                channel,
                track,
                user.DisplayName);
            var status = result.StartsImmediately ? "Starting" : $"Queued at position {result.Position}";
            await respondAsync($"{status}: {FormatTrack(track)}", null);
            return;
        }

        foreach (var expired in _pendingSelections.Where(item => item.Value.ExpiresAt <= DateTimeOffset.UtcNow))
        {
            _pendingSelections.TryRemove(expired.Key, out _);
        }

        var selectionId = Guid.NewGuid().ToString("N");
        _pendingSelections[selectionId] = new PendingTrackSelection(
            user.Id,
            user.Guild.Id,
            voiceChannel,
            channel,
            user.DisplayName,
            matches.Select(match => match.Track).ToArray(),
            DateTimeOffset.UtcNow.AddMinutes(2));

        var lines = matches.Select((match, index) => $"{index + 1}. {FormatTrack(match.Track)}");
        var components = new ComponentBuilder();
        for (var index = 0; index < matches.Count; index++)
        {
            components.WithButton((index + 1).ToString(), $"track:{selectionId}:{index}", ButtonStyle.Primary);
        }

        await respondAsync(
            $"I found several possible matches. Choose one within two minutes:\n{string.Join('\n', lines)}",
            components.Build());
    }

    private Task OnButtonExecutedAsync(SocketMessageComponent component) =>
        RunDetached(() => HandleButtonInteractionAsync(component), nameof(OnButtonExecutedAsync));

    private async Task HandleButtonInteractionAsync(SocketMessageComponent component)
    {
        try
        {
            await HandleButtonExecutedAsync(component);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Track selection button {CustomId} failed", component.Data.CustomId);
            if (!component.HasResponded)
            {
                await component.RespondAsync("The track selection failed. Check the bot logs for details.", ephemeral: true);
            }
        }
    }

    private async Task HandleButtonExecutedAsync(SocketMessageComponent component)
    {
        var parts = component.Data.CustomId.Split(':');
        if (parts.Length != 3 || parts[0] != "track" || !int.TryParse(parts[2], out var index))
        {
            return;
        }

        if (!_pendingSelections.TryGetValue(parts[1], out var selection)
            || selection.ExpiresAt <= DateTimeOffset.UtcNow
            || index < 0
            || index >= selection.Tracks.Count)
        {
            _pendingSelections.TryRemove(parts[1], out _);
            await component.RespondAsync("That selection has expired. Search again.", ephemeral: true);
            return;
        }

        if (component.User.Id != selection.UserId)
        {
            await component.RespondAsync("Only the user who started the search can choose a result.", ephemeral: true);
            return;
        }

        if (component.User is not SocketGuildUser user || user.VoiceChannel?.Id != selection.VoiceChannel.Id)
        {
            await component.RespondAsync("Rejoin the voice channel where you started this search, or search again.", ephemeral: true);
            return;
        }
        if (!_pendingSelections.TryRemove(parts[1], out _))
        {
            await component.RespondAsync("That selection has already been used.", ephemeral: true);
            return;
        }
        var track = selection.Tracks[index];
        var result = playbackManager.Enqueue(
            selection.GuildId,
            selection.VoiceChannel,
            selection.TextChannel,
            track,
            selection.RequestedBy);
        var status = result.StartsImmediately ? "Starting" : $"Queued at position {result.Position}";
        await component.UpdateAsync(message =>
        {
            message.Content = SafeText.Message($"{status}: {FormatTrack(track)}");
            message.Components = new ComponentBuilder().Build();
        });
    }

    private async Task HandleNowPlayingAsync(SocketSlashCommand command)
    {
        var status = playbackManager.GetStatus(GetGuildId(command));
        if (status?.Current is not { } track)
        {
            await RespondAsync(command, "Nothing is playing.");
            return;
        }

        var playbackState = status.IsPaused ? "Paused" : "Playing";
        var duration = track.Duration is { } value ? $" - {FormatDuration(value)}" : string.Empty;
        await RespondAsync(
            command,
            $"{playbackState}: **{track.Title}** - *{track.Artist}*\nAlbum: *{track.Album}*{duration}\nRequested by {status.RequestedBy}");
    }

    private async Task HandleQueueAsync(SocketSlashCommand command)
    {
        var status = playbackManager.GetStatus(GetGuildId(command));
        if (status is null || (status.Current is null && status.Queue.Count == 0))
        {
            await RespondAsync(command, "The queue is empty.");
            return;
        }

        var lines = new List<string>();
        if (status.Current is { } current)
        {
            lines.Add($"Now: **{current.Title}** - *{current.Artist}*{(status.IsPaused ? " (paused)" : string.Empty)}");
        }

        lines.AddRange(status.Queue.Take(10).Select((track, index) =>
            $"{index + 1}. **{track.Title}** - *{track.Artist}*"));
        if (status.Queue.Count > 10)
        {
            lines.Add($"...and {status.Queue.Count - 10} more.");
        }

        await RespondAsync(command, string.Join('\n', lines));
    }

    private async Task HandlePlaylistAsync(SocketSlashCommand command)
    {
        var query = command.Data.Options.FirstOrDefault(option => option.Name == "query")?.Value?.ToString();
        if (string.IsNullOrWhiteSpace(query))
        {
            await HandlePlaylistListAsync(command);
            return;
        }

        await HandlePlaylistPlayAsync(command, query);
    }

    private async Task HandlePlaylistListAsync(SocketSlashCommand command)
    {
        await command.DeferAsync();
        var playlists = await plexClient.GetAudioPlaylistsAsync();
        if (playlists.Count == 0)
        {
            await command.ModifyOriginalResponseAsync(message =>
                message.Content = "No audio playlists are available to the configured Plex user.");
            return;
        }

        var lines = playlists.Take(25).Select(playlist =>
            $"- **{playlist.Title}** - {playlist.TrackCount} tracks{(playlist.IsSmart ? " (smart)" : string.Empty)}").ToList();
        if (playlists.Count > 25)
        {
            lines.Add($"...and {playlists.Count - 25} more. Start typing a query in `/playlist` to find them.");
        }

        await command.ModifyOriginalResponseAsync(message => message.Content = SafeText.Message(string.Join('\n', lines)));
    }

    private async Task HandlePlaylistPlayAsync(
        SocketSlashCommand command,
        string name)
    {
        if (command.User is not SocketGuildUser user || user.VoiceChannel is null)
        {
            await command.RespondAsync("Join a voice channel before playing a playlist.", ephemeral: true);
            return;
        }

        var shuffle = command.Data.Options.FirstOrDefault(option => option.Name == "shuffle")?.Value as bool? ?? false;
        await command.DeferAsync();

        var playlist = await plexClient.FindAudioPlaylistAsync(name, _shutdown.Token);
        if (playlist is null)
        {
            await command.ModifyOriginalResponseAsync(message =>
                message.Content = SafeText.Message($"No Plex audio playlist matched `{name}`."));
            return;
        }

        var tracks = (await plexClient.GetPlaylistTracksAsync(playlist.RatingKey, _shutdown.Token)).ToList();
        if (tracks.Count == 0)
        {
            await command.ModifyOriginalResponseAsync(message =>
                message.Content = SafeText.Message($"The Plex playlist **{playlist.Title}** contains no playable tracks."));
            return;
        }

        if (shuffle)
        {
            Shuffle(tracks);
        }

        var result = playbackManager.EnqueueRange(
            user.Guild.Id,
            user.VoiceChannel ?? throw new InvalidOperationException("Rejoin voice before playing a playlist."),
            command.Channel,
            tracks,
            user.DisplayName);
        var unavailable = Math.Max(0, playlist.TrackCount - tracks.Count);
        var status = result.StartsImmediately ? "Starting now" : $"Queued from position {result.Position}";
        var unavailableText = unavailable > 0 ? $" Skipped {unavailable} unavailable entries." : string.Empty;
        var shuffleText = shuffle ? " in shuffled order" : string.Empty;

        await command.ModifyOriginalResponseAsync(message =>
            message.Content = SafeText.Message($"{status}: **{playlist.Title}** ({tracks.Count} tracks{shuffleText}).{unavailableText}"));
    }

    private async Task HandleMessagePlaylistAsync(
        SocketUserMessage message,
        SocketGuildUser user,
        string arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            var playlists = await plexClient.GetAudioPlaylistsAsync();
            if (playlists.Count == 0)
            {
                await message.Channel.SendMessageAsync("No audio playlists are available to the configured Plex user.");
                return;
            }

            var lines = playlists.Take(25).Select(playlist =>
                $"- **{playlist.Title}** - {playlist.TrackCount} tracks{(playlist.IsSmart ? " (smart)" : string.Empty)}").ToList();
            if (playlists.Count > 25)
            {
                lines.Add($"...and {playlists.Count - 25} more.");
            }

            await message.Channel.SendMessageAsync(SafeText.Message(string.Join('\n', lines)), allowedMentions: AllowedMentions.None);
            return;
        }

        if (user.VoiceChannel is null)
        {
            await message.Channel.SendMessageAsync("Join a voice channel before playing a playlist.");
            return;
        }

        var shuffle = arguments.StartsWith("--shuffle ", StringComparison.OrdinalIgnoreCase);
        var name = shuffle ? arguments[10..].Trim() : arguments;
        var playlist = await plexClient.FindAudioPlaylistAsync(name, _shutdown.Token);
        if (playlist is null)
        {
            await message.Channel.SendMessageAsync(SafeText.Message($"No Plex audio playlist matched `{name}`."), allowedMentions: AllowedMentions.None);
            return;
        }

        var tracks = (await plexClient.GetPlaylistTracksAsync(playlist.RatingKey, _shutdown.Token)).ToList();
        if (tracks.Count == 0)
        {
            await message.Channel.SendMessageAsync(SafeText.Message($"The Plex playlist **{playlist.Title}** contains no playable tracks."), allowedMentions: AllowedMentions.None);
            return;
        }

        if (shuffle)
        {
            Shuffle(tracks);
        }

        var result = playbackManager.EnqueueRange(
            user.Guild.Id,
            user.VoiceChannel ?? throw new InvalidOperationException("Rejoin voice before playing a playlist."),
            message.Channel,
            tracks,
            user.DisplayName);
        var unavailable = Math.Max(0, playlist.TrackCount - tracks.Count);
        var status = result.StartsImmediately ? "Starting now" : $"Queued from position {result.Position}";
        var unavailableText = unavailable > 0 ? $" Skipped {unavailable} unavailable entries." : string.Empty;
        await message.Channel.SendMessageAsync(
            SafeText.Message($"{status}: **{playlist.Title}** ({tracks.Count} tracks{(shuffle ? " in shuffled order" : string.Empty)}).{unavailableText}"), allowedMentions: AllowedMentions.None);
    }

    private static IReadOnlyList<ApplicationCommandProperties> BuildCommands() =>
    [
        new SlashCommandBuilder()
            .WithName("play")
            .WithDescription("Search Plex (or play a YouTube URL) and play or queue the best matching track")
            .AddOption("query", ApplicationCommandOptionType.String, "Song, album, artist, or YouTube URL", isRequired: true)
            .Build(),
        new SlashCommandBuilder()
            .WithName("youtube")
            .WithDescription("Search YouTube or play a YouTube URL")
            .AddOption("query", ApplicationCommandOptionType.String, "Search terms or YouTube URL", isRequired: true)
            .Build(),
        new SlashCommandBuilder()
            .WithName("playlist")
            .WithDescription("Browse or play Plex music playlists")
            .AddOption(new SlashCommandOptionBuilder()
                .WithName("query")
                .WithDescription("Plex playlist name; omit to list playlists")
                .WithType(ApplicationCommandOptionType.String)
                .WithRequired(false)
                .WithAutocomplete(true))
            .AddOption(new SlashCommandOptionBuilder()
                .WithName("shuffle")
                .WithDescription("Shuffle before adding tracks to the queue")
                .WithType(ApplicationCommandOptionType.Boolean)
                .WithRequired(false))
            .Build(),
        SimpleCommand("skip", "Skip the current track"),
        SimpleCommand("pause", "Pause playback"),
        SimpleCommand("resume", "Resume paused playback"),
        SimpleCommand("stop", "Stop playback and clear the queue"),
        SimpleCommand("leave", "Stop playback and disconnect the bot"),
        SimpleCommand("nowplaying", "Show the current track"),
        SimpleCommand("queue", "Show the current queue")
    ];

    private static SlashCommandProperties SimpleCommand(string name, string description) =>
        new SlashCommandBuilder().WithName(name).WithDescription(description).Build();

    private static ulong GetGuildId(SocketSlashCommand command) =>
        command.GuildId ?? throw new InvalidOperationException("This command can only be used in a server.");

    private static Task RespondAsync(SocketSlashCommand command, string message) =>
        command.RespondAsync(SafeText.Message(message), allowedMentions: AllowedMentions.None);

    private static string FormatDuration(TimeSpan duration) =>
        duration.TotalHours >= 1 ? duration.ToString(@"h\:mm\:ss") : duration.ToString(@"m\:ss");

    private string FormatNowPlaying(ulong guildId)
    {
        var status = playbackManager.GetStatus(guildId);
        if (status?.Current is not { } track)
        {
            return "Nothing is playing.";
        }

        return SafeText.Message($"{(status.IsPaused ? "Paused" : "Playing")}: {FormatTrack(track)}\nRequested by {status.RequestedBy}");
    }

    private string FormatQueue(ulong guildId)
    {
        var status = playbackManager.GetStatus(guildId);
        if (status is null || (status.Current is null && status.Queue.Count == 0))
        {
            return "The queue is empty.";
        }

        var lines = new List<string>();
        if (status.Current is { } current)
        {
            lines.Add($"Now: {FormatTrack(current)}{(status.IsPaused ? " (paused)" : string.Empty)}");
        }

        lines.AddRange(status.Queue.Take(10).Select((track, index) => $"{index + 1}. {FormatTrack(track)}"));
        if (status.Queue.Count > 10)
        {
            lines.Add($"...and {status.Queue.Count - 10} more.");
        }

        return SafeText.Message(string.Join('\n', lines));
    }

    private static string FormatTrack(PlexTrack track)
    {
        var duration = track.Duration is { } value ? $" ({FormatDuration(value)})" : string.Empty;
        return $"**{track.Title}** - *{track.Artist}* - *{track.Album}*{duration}";
    }

    private static string Truncate(string value, int maximumLength) =>
        value.Length <= maximumLength ? value : value[..(maximumLength - 3)] + "...";

    private static void Shuffle<T>(IList<T> items)
    {
        for (var index = items.Count - 1; index > 0; index--)
        {
            var swapIndex = Random.Shared.Next(index + 1);
            (items[index], items[swapIndex]) = (items[swapIndex], items[index]);
        }
    }
}

internal sealed record PendingTrackSelection(
    ulong UserId,
    ulong GuildId,
    IVoiceChannel VoiceChannel,
    IMessageChannel TextChannel,
    string RequestedBy,
    IReadOnlyList<PlexTrack> Tracks,
    DateTimeOffset ExpiresAt);
