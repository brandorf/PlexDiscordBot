using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Discord;
using Discord.Audio;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace PlexDiscordBot;

internal sealed class PlaybackManager(
    IOptions<BotOptions> options,
    ILogger<PlaybackManager> logger,
    YtDlpClient? ytDlp = null)
    : IAsyncDisposable
{
    private readonly Dictionary<ulong, PlayerSlot> _players = new();
    private readonly object _playersLock = new();
    private bool _disposed;

    private sealed class PlayerSlot(GuildPlayer player)
    {
        public GuildPlayer Player { get; } = player;
        public Task? Closing { get; set; }
    }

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
        return EnqueueRange(guildId, voiceChannel, textChannel, [track], requestedBy);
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

        ArgumentNullException.ThrowIfNull(voiceChannel);
        lock (_playersLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_players.TryGetValue(guildId, out var slot))
            {
                slot = new PlayerSlot(new GuildPlayer(
                    options.Value.FfmpegPath,
                    options.Value.VolumePercent,
                    options.Value.AudioNormalization,
                    IdleTimeout,
                    logger,
                    ytDlp));
                _players.Add(guildId, slot);
            }

            if (slot.Closing is not null)
            {
                throw new InvalidOperationException("The bot is still leaving voice. Try again after it disconnects.");
            }

            var items = tracks.Select(track => new QueuedTrack(track, voiceChannel, textChannel, requestedBy)).ToArray();
            return slot.Player.EnqueueRange(items);
        }
    }

    public bool Skip(ulong guildId) =>
        WithPlayer(guildId, player => player.Skip());

    public bool Pause(ulong guildId) =>
        WithPlayer(guildId, player => player.Pause());

    public bool Resume(ulong guildId) =>
        WithPlayer(guildId, player => player.Resume());

    public bool Stop(ulong guildId) =>
        WithPlayer(guildId, player => player.Stop());

    private bool WithPlayer(ulong guildId, Func<GuildPlayer, bool> action)
    {
        lock (_playersLock)
        {
            return !_disposed && _players.TryGetValue(guildId, out var slot)
                && slot.Closing is null && action(slot.Player);
        }
    }

    public async Task<bool> LeaveAsync(ulong guildId)
    {
        Task closing;
        lock (_playersLock)
        {
            if (!_players.TryGetValue(guildId, out var slot))
            {
                return false;
            }

            closing = ClosePlayer(guildId, slot);
        }

        await closing;
        return true;
    }

    private Task ClosePlayer(ulong guildId, PlayerSlot slot) =>
        slot.Closing ??= Task.Run(async () =>
        {
            try
            {
                await slot.Player.DisposeAsync();
            }
            finally
            {
                lock (_playersLock)
                {
                    _players.Remove(guildId);
                }
            }
        });

    public PlaybackStatus? GetStatus(ulong guildId)
    {
        lock (_playersLock)
        {
            return !_disposed && _players.TryGetValue(guildId, out var slot) && slot.Closing is null
                ? slot.Player.GetStatus() : null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task[] closing;
        lock (_playersLock)
        {
            _disposed = true;
            closing = _players.Select(pair => ClosePlayer(pair.Key, pair.Value)).ToArray();
        }

        await Task.WhenAll(closing);
    }

    internal static AudioOutStream CreateMusicStream(IAudioClient audioClient, IVoiceChannel voiceChannel, ILogger logger)
    {
        var channelBitrate = voiceChannel.Bitrate;
        if (channelBitrate <= 0)
        {
            throw new InvalidOperationException("The voice channel did not provide a valid bitrate.");
        }

        var bitrate = Math.Min(channelBitrate, 384_000);
        logger.LogInformation(
            "Voice channel {ChannelId}: configured bitrate {ChannelBitrate} bps, Opus target {EncoderBitrate} bps (48 kHz stereo)",
            voiceChannel.Id, channelBitrate, bitrate);
        return audioClient.CreatePCMStream(AudioApplication.Music, bitrate: bitrate, bufferMillis: 1000);
    }

    internal static IReadOnlyList<string> BuildFfmpegArguments(
        string streamUrl,
        int volumePercent,
        string audioNormalization = "Off")
    {
        ArgumentOutOfRangeException.ThrowIfNegative(volumePercent);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(volumePercent, 100);
        if (!string.Equals(audioNormalization, "Off", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(audioNormalization, "Loudness", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Audio normalization must be Off or Loudness.", nameof(audioNormalization));
        }

        var arguments = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-nostdin", "-re", "-i", streamUrl,
            "-vn", "-ac", "2", "-ar", "48000"
        };
        var filters = new List<string>();
        if (string.Equals(audioNormalization, "Loudness", StringComparison.OrdinalIgnoreCase))
        {
            filters.Add("loudnorm=I=-16:LRA=11:TP=-1.5");
        }
        if (volumePercent != 100)
        {
            filters.Add("volume=" + (volumePercent / 100m).ToString(CultureInfo.InvariantCulture));
        }
        if (filters.Count > 0)
        {
            arguments.Add("-af");
            arguments.Add(string.Join(',', filters));
        }
        arguments.AddRange(["-f", "s16le", "pipe:1"]);
        return arguments;
    }

    private sealed class GuildPlayer : IAsyncDisposable
    {
        private readonly string _ffmpegPath;
        private readonly int _volumePercent;
        private readonly string _audioNormalization;
        private readonly TimeSpan? _idleTimeout;
        private readonly ILogger _logger;
        private readonly YtDlpClient? _ytDlp;
        private readonly ConcurrentQueue<QueuedTrack> _queue = new();
        private readonly SemaphoreSlim _queueSignal = new(0);
        private readonly AsyncPauseGate _pauseGate = new();
        private readonly CancellationTokenSource _lifetime = new();
        private readonly object _stateLock = new();
        private readonly Task _worker;
        private CancellationTokenSource? _trackCancellation;
        private IAudioClient? _audioClient;
        private IVoiceChannel? _voiceChannel;
        private ulong? _voiceChannelId;
        private QueuedTrack? _current;
        private bool _paused;

        public GuildPlayer(
            string ffmpegPath,
            int volumePercent,
            string audioNormalization,
            TimeSpan? idleTimeout,
            ILogger logger,
            YtDlpClient? ytDlp)
        {
            _ytDlp = ytDlp;
            _ffmpegPath = ffmpegPath;
            _volumePercent = volumePercent;
            _audioNormalization = audioNormalization;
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
            lock (_stateLock)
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
            lock (_stateLock)
            {
                var changed = !_queue.IsEmpty;
                _queue.Clear();
                while (_queueSignal.Wait(0)) { }
                if (_current is not null)
                {
                    changed = true;
                    _trackCancellation?.Cancel();
                }

                _paused = false;
                _pauseGate.Set();
                return changed;
            }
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

                    using var trackCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                    QueuedTrack item;
                    lock (_stateLock)
                    {
                        if (!_queue.TryDequeue(out item!))
                        {
                            continue;
                        }
                        _current = item;
                        _trackCancellation = trackCancellation;
                        _paused = false;
                        _pauseGate.Set();
                    }

                    try
                    {
                        await EnsureConnectedAsync(item.VoiceChannel, trackCancellation.Token);
                        trackCancellation.Token.ThrowIfCancellationRequested();
                        await TrySendMessageAsync(
                            item.TextChannel,
                            $"Now playing **{item.Track.Title}** - *{item.Track.Artist}* (requested by {item.RequestedBy})");
                        await PlayTrackAsync(item.Track, item.VoiceChannel, trackCancellation.Token);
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

                        await DisconnectAsync();
                    }
                    catch (Exception exception)
                    {
                        _logger.LogError(exception, "Playback failed for {Artist} - {Title}", item.Track.Artist, item.Track.Title);
                        await TrySendMessageAsync(
                            item.TextChannel,
                            $"Playback failed for **{item.Track.Title}**. Check the bot logs and Plex/yt-dlp/FFmpeg connectivity.");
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

            try
            {
                await DisconnectIdleAsync(idleTimeout);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Idle voice disconnect failed; will retry after the idle timeout");
                return false;
            }

            // The signal was not consumed, so keep waiting for the next track.
            await _queueSignal.WaitAsync(_lifetime.Token);
            return true;
        }

        private async Task DisconnectIdleAsync(TimeSpan idleTimeout)
        {
            _logger.LogInformation(
                "Leaving the voice channel after {IdleSeconds} seconds with nothing playing",
                (int)idleTimeout.TotalSeconds);
            await DisconnectAsync();
        }

        private async Task DisconnectAsync()
        {
            var voiceChannel = _voiceChannel;
            if (voiceChannel is null)
            {
                return;
            }

            // The channel owns the audio client and clears the guild's voice state on disconnect.
            // AudioClient.StopAsync only signals cancellation in the patched Discord.Net build.
            await voiceChannel.DisconnectAsync();
            _audioClient = null;
            _voiceChannel = null;
            _voiceChannelId = null;
            _logger.LogInformation("Left voice channel {ChannelId}", voiceChannel.Id);
        }

        private async Task EnsureConnectedAsync(IVoiceChannel voiceChannel, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_audioClient is not null
                && _voiceChannelId == voiceChannel.Id
                && _audioClient.ConnectionState == ConnectionState.Connected)
            {
                return;
            }

            await DisconnectAsync();

            for (var attempt = 1; attempt <= 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    // Discord.Net cannot cancel ConnectAsync. Keep ownership until it finishes.
                    _audioClient = await voiceChannel.ConnectAsync(selfDeaf: true);
                    _voiceChannel = voiceChannel;
                    _voiceChannelId = voiceChannel.Id;
                    cancellationToken.ThrowIfCancellationRequested();
                    return;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (attempt == 3)
                    {
                        throw new InvalidOperationException(
                            $"Could not join '{voiceChannel.Name}' after 3 attempts. Wait a few minutes before retrying.", exception);
                    }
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

                    await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken);
                }
            }
        }

        private async Task PlayTrackAsync(PlexTrack track, IVoiceChannel voiceChannel, CancellationToken cancellationToken)
        {
            if (track.SourceUrl is { } sourceUrl)
            {
                // YouTube stream URLs expire, so resolve right before playback.
                var resolver = _ytDlp ?? throw new InvalidOperationException("yt-dlp is not configured.");
                track = track with { StreamUrl = await resolver.ResolveStreamUrlAsync(sourceUrl, cancellationToken) };
            }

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

            foreach (var argument in BuildFfmpegArguments(track.StreamUrl, _volumePercent, _audioNormalization))
            {
                ffmpeg.StartInfo.ArgumentList.Add(argument);
            }

            if (!ffmpeg.Start())
            {
                throw new InvalidOperationException("FFmpeg could not be started.");
            }

            Task<string>? errorTask = null;
            try
            {
                errorTask = ffmpeg.StandardError.ReadToEndAsync();
                await using var discordStream = CreateMusicStream(_audioClient!, voiceChannel, _logger);
                var buffer = new byte[3840];
                while (true)
                {
                    await _pauseGate.WaitAsync(cancellationToken);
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
                    var error = SafeText.RedactStreamCredentials(await errorTask, track.StreamUrl);
                    throw new InvalidOperationException($"FFmpeg exited with code {ffmpeg.ExitCode}: {error}");
                }
            }
            finally
            {
                if (!ffmpeg.HasExited)
                {
                    ffmpeg.Kill(entireProcessTree: true);
                }
                await ffmpeg.WaitForExitAsync();
                if (errorTask is not null)
                {
                    await errorTask;
                }
            }
        }

        private async Task TrySendMessageAsync(IMessageChannel channel, string message)
        {
            try
            {
                await channel.SendMessageAsync(SafeText.Message(message), allowedMentions: AllowedMentions.None);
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

            finally
            {
                try
                {
                    await DisconnectAsync();
                }
                finally
                {
                    _queueSignal.Dispose();
                    _lifetime.Dispose();
                }
            }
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
