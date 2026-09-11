using System.Collections.Concurrent;
using System.Diagnostics;
using Discord;
using Discord.Audio;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace PlexDiscordBot;

internal sealed class PlaybackManager(IOptions<BotOptions> options, ILogger<PlaybackManager> logger)
    : IAsyncDisposable
{
    private readonly ConcurrentDictionary<ulong, GuildPlayer> _players = new();

    private TimeSpan? IdleTimeout =>
        options.Value.IdleDisconnectSeconds > 0
            ? TimeSpan.FromSeconds(options.Value.IdleDisconnectSeconds)
            : null;

    public QueueResult Enqueue(
        ulong guildId,
        IVoiceChannel voiceChannel,
        IMessageChannel textChannel,
        PlexTrack track,
        string requestedBy)
    {
        var player = _players.GetOrAdd(
            guildId,
            _ => new GuildPlayer(options.Value.FfmpegPath, IdleTimeout, logger));

        return player.Enqueue(new QueuedTrack(track, voiceChannel, textChannel, requestedBy));
    }

    public QueueResult EnqueueRange(
        ulong guildId,
        IVoiceChannel voiceChannel,
        IMessageChannel textChannel,
        IReadOnlyList<PlexTrack> tracks,
        string requestedBy)
    {
        if (tracks.Count == 0)
        {
            throw new ArgumentException("At least one track is required.", nameof(tracks));
        }

        var player = _players.GetOrAdd(
            guildId,
            _ => new GuildPlayer(options.Value.FfmpegPath, IdleTimeout, logger));
        var items = tracks
            .Select(track => new QueuedTrack(track, voiceChannel, textChannel, requestedBy))
            .ToArray();
        return player.EnqueueRange(items);
    }

    public bool Skip(ulong guildId) =>
        _players.TryGetValue(guildId, out var player) && player.Skip();

    public bool Pause(ulong guildId) =>
        _players.TryGetValue(guildId, out var player) && player.Pause();

    public bool Resume(ulong guildId) =>
        _players.TryGetValue(guildId, out var player) && player.Resume();

    public bool Stop(ulong guildId) =>
        _players.TryGetValue(guildId, out var player) && player.Stop();

    public async Task<bool> LeaveAsync(ulong guildId)
    {
        if (!_players.TryRemove(guildId, out var player))
        {
            return false;
        }

        await player.DisposeAsync();
        return true;
    }

    public PlaybackStatus? GetStatus(ulong guildId) =>
        _players.TryGetValue(guildId, out var player) ? player.GetStatus() : null;

    public async ValueTask DisposeAsync()
    {
        foreach (var player in _players.Values)
        {
            await player.DisposeAsync();
        }

        _players.Clear();
    }

    private sealed class GuildPlayer : IAsyncDisposable
    {
        private readonly string _ffmpegPath;
        private readonly TimeSpan? _idleTimeout;
        private readonly ILogger _logger;
        private readonly ConcurrentQueue<QueuedTrack> _queue = new();
        private readonly SemaphoreSlim _queueSignal = new(0);
        private readonly ManualResetEventSlim _pauseGate = new(true);
        private readonly CancellationTokenSource _lifetime = new();
        private readonly object _stateLock = new();
        private readonly Task _worker;
        private CancellationTokenSource? _trackCancellation;
        private IAudioClient? _audioClient;
        private ulong? _voiceChannelId;
        private QueuedTrack? _current;
        private bool _paused;

        public GuildPlayer(string ffmpegPath, TimeSpan? idleTimeout, ILogger logger)
        {
            _ffmpegPath = ffmpegPath;
            _idleTimeout = idleTimeout;
            _logger = logger;
            _worker = Task.Run(PlayQueueAsync);
        }

        public QueueResult Enqueue(QueuedTrack item)
        {
            return EnqueueRange([item]);
        }

        public QueueResult EnqueueRange(IReadOnlyList<QueuedTrack> items)
        {
            var startsImmediately = _current is null && _queue.IsEmpty;
            var position = _queue.Count + (_current is null ? 1 : 2);
            foreach (var item in items)
            {
                _queue.Enqueue(item);
            }

            _queueSignal.Release(items.Count);
            return new QueueResult(position, startsImmediately);
        }

        public bool Skip()
        {
            lock (_stateLock)
            {
                if (_current is null)
                {
                    return false;
                }

                _trackCancellation?.Cancel();
                _pauseGate.Set();
                return true;
            }
        }

        public bool Pause()
        {
            lock (_stateLock)
            {
                if (_current is null || _paused)
                {
                    return false;
                }

                _paused = true;
                _pauseGate.Reset();
                return true;
            }
        }

        public bool Resume()
        {
            lock (_stateLock)
            {
                if (_current is null || !_paused)
                {
                    return false;
                }

                _paused = false;
                _pauseGate.Set();
                return true;
            }
        }

        public bool Stop()
        {
            var changed = false;
            while (_queue.TryDequeue(out _))
            {
                changed = true;
            }

            lock (_stateLock)
            {
                if (_current is not null)
                {
                    changed = true;
                    _trackCancellation?.Cancel();
                }

                _paused = false;
                _pauseGate.Set();
            }

            return changed;
        }

        public PlaybackStatus GetStatus()
        {
            lock (_stateLock)
            {
                return new PlaybackStatus(
                    _current?.Track,
                    _current?.RequestedBy,
                    _paused,
                    _queue.Select(item => item.Track).ToArray());
            }
        }

        private async Task PlayQueueAsync()
        {
            try
            {
                while (!_lifetime.IsCancellationRequested)
                {
                    if (!await WaitForNextTrackAsync())
                    {
                        continue;
                    }

                    if (!_queue.TryDequeue(out var item))
                    {
                        continue;
                    }

                    using var trackCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                    lock (_stateLock)
                    {
                        _current = item;
                        _trackCancellation = trackCancellation;
                        _paused = false;
                        _pauseGate.Set();
                    }

                    try
                    {
                        await EnsureConnectedAsync(item.VoiceChannel);
                        await TrySendMessageAsync(
                            item.TextChannel,
                            $"Now playing **{item.Track.Title}** — *{item.Track.Artist}* (requested by {item.RequestedBy})");
                        await PlayTrackAsync(item.Track, trackCancellation.Token);
                    }
                    catch (OperationCanceledException) when (trackCancellation.IsCancellationRequested)
                    {
                    }
                    catch (OperationCanceledException exception)
                    {
                        _logger.LogWarning(
                            exception,
                            "Discord closed the voice connection while streaming {Artist} - {Title}",
                            item.Track.Artist,
                            item.Track.Title);
                        await TrySendMessageAsync(
                            item.TextChannel,
                            $"Lost the Discord voice connection while playing **{item.Track.Title}**. Try again in a minute.");

                        if (_audioClient is not null)
                        {
                            await _audioClient.StopAsync();
                            _audioClient.Dispose();
                            _audioClient = null;
                            _voiceChannelId = null;
                        }
                    }
                    catch (Exception exception)
                    {
                        _logger.LogError(exception, "Playback failed for {Artist} - {Title}", item.Track.Artist, item.Track.Title);
                        await TrySendMessageAsync(
                            item.TextChannel,
                            $"Playback failed for **{item.Track.Title}**. Check the bot logs and Plex/FFmpeg connectivity.");
                    }
                    finally
                    {
                        lock (_stateLock)
                        {
                            _current = null;
                            _trackCancellation = null;
                            _paused = false;
                            _pauseGate.Set();
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
        }

        /// <summary>
        ///     Waits for the next queued track, disconnecting from voice if the queue stays empty
        ///     for longer than the configured idle timeout.
        /// </summary>
        /// <returns><see langword="true"/> when a queued track is ready to be dequeued.</returns>
        private async Task<bool> WaitForNextTrackAsync()
        {
            if (_idleTimeout is not { } idleTimeout || _audioClient is null)
            {
                await _queueSignal.WaitAsync(_lifetime.Token);
                return true;
            }

            if (await _queueSignal.WaitAsync(idleTimeout, _lifetime.Token))
            {
                return true;
            }

            await DisconnectIdleAsync(idleTimeout);

            // The signal was not consumed, so keep waiting for the next track.
            await _queueSignal.WaitAsync(_lifetime.Token);
            return true;
        }

        private async Task DisconnectIdleAsync(TimeSpan idleTimeout)
        {
            IAudioClient? audioClient;
            lock (_stateLock)
            {
                audioClient = _audioClient;
                _audioClient = null;
                _voiceChannelId = null;
            }

            if (audioClient is null)
            {
                return;
            }

            _logger.LogInformation(
                "Leaving the voice channel after {IdleSeconds} seconds with nothing playing",
                (int)idleTimeout.TotalSeconds);

            try
            {
                await audioClient.StopAsync();
            }
            catch (Exception exception)
            {
                _logger.LogDebug(exception, "Failed to cleanly stop the idle voice connection");
            }
            finally
            {
                audioClient.Dispose();
            }
        }

        private async Task EnsureConnectedAsync(IVoiceChannel voiceChannel)
        {
            if (_audioClient is not null
                && _voiceChannelId == voiceChannel.Id
                && _audioClient.ConnectionState == ConnectionState.Connected)
            {
                return;
            }

            if (_audioClient is not null)
            {
                await _audioClient.StopAsync();
                _audioClient.Dispose();
                _audioClient = null;
                _voiceChannelId = null;
            }

            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    _audioClient = await voiceChannel.ConnectAsync(selfDeaf: true);
                    _voiceChannelId = voiceChannel.Id;
                    return;
                }
                catch (Exception exception) when (exception is not OperationCanceledException && attempt < 3)
                {
                    _logger.LogWarning(
                        exception,
                        "Discord voice connection to {ChannelName} timed out on attempt {Attempt}; resetting the voice session",
                        voiceChannel.Name,
                        attempt);

                    if (voiceChannel is SocketVoiceChannel socketVoiceChannel)
                    {
                        try
                        {
                            await socketVoiceChannel.DisconnectAsync();
                        }
                        catch (Exception disconnectException)
                        {
                            _logger.LogDebug(disconnectException, "Could not reset the failed Discord voice session");
                        }
                    }

                    await Task.Delay(TimeSpan.FromSeconds(attempt * 2), _lifetime.Token);
                }
            }

            throw new InvalidOperationException(
                $"Could not join the voice channel '{voiceChannel.Name}' after 3 attempts. " +
                "Discord may be rate limiting the bot's voice session, or the DAVE/MLS handshake " +
                "may be failing; wait a few minutes before retrying.");
        }

        private async Task PlayTrackAsync(PlexTrack track, CancellationToken cancellationToken)
        {
            using var ffmpeg = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = _ffmpegPath,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            foreach (var argument in new[]
            {
                "-hide_banner", "-loglevel", "error", "-nostdin", "-re", "-i", track.StreamUrl,
                "-vn", "-ac", "2", "-ar", "48000", "-f", "s16le", "pipe:1"
            })
            {
                ffmpeg.StartInfo.ArgumentList.Add(argument);
            }

            if (!ffmpeg.Start())
            {
                throw new InvalidOperationException("FFmpeg could not be started.");
            }

            var errorTask = ffmpeg.StandardError.ReadToEndAsync(cancellationToken);
            await using var discordStream = _audioClient!.CreatePCMStream(
                AudioApplication.Music,
                bufferMillis: 1000);

            try
            {
                var buffer = new byte[3840];
                while (true)
                {
                    _pauseGate.Wait(cancellationToken);
                    var bytesRead = await ffmpeg.StandardOutput.BaseStream.ReadAsync(buffer, cancellationToken);
                    if (bytesRead == 0)
                    {
                        break;
                    }

                    await discordStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                }

                await ffmpeg.WaitForExitAsync(cancellationToken);
                await discordStream.FlushAsync(cancellationToken);

                if (ffmpeg.ExitCode != 0)
                {
                    var error = await errorTask;
                    throw new InvalidOperationException($"FFmpeg exited with code {ffmpeg.ExitCode}: {error}");
                }
            }
            finally
            {
                if (!ffmpeg.HasExited)
                {
                    ffmpeg.Kill(entireProcessTree: true);
                }
            }
        }

        private async Task TrySendMessageAsync(IMessageChannel channel, string message)
        {
            try
            {
                await channel.SendMessageAsync(message);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Could not send a playback status message");
            }
        }

        public async ValueTask DisposeAsync()
        {
            Stop();
            _lifetime.Cancel();
            _queueSignal.Release();

            try
            {
                await _worker;
            }
            catch (OperationCanceledException)
            {
            }

            if (_audioClient is not null)
            {
                await _audioClient.StopAsync();
                _audioClient.Dispose();
            }

            _pauseGate.Dispose();
            _queueSignal.Dispose();
            _lifetime.Dispose();
        }
    }
}

internal sealed record QueuedTrack(
    PlexTrack Track,
    IVoiceChannel VoiceChannel,
    IMessageChannel TextChannel,
    string RequestedBy);

internal sealed record QueueResult(int Position, bool StartsImmediately);

internal sealed record PlaybackStatus(
    PlexTrack? Current,
    string? RequestedBy,
    bool IsPaused,
    IReadOnlyList<PlexTrack> Queue);
