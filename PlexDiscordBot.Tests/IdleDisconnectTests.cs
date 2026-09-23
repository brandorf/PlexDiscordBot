using Discord;
using Discord.Audio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace PlexDiscordBot.Tests;

public sealed class IdleDisconnectTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppedTrackLeavesThroughChannelAfterIdleTimeout(bool failFirstDisconnect)
    {
        var connecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new TaskCompletionSource<IAudioClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var voice = new Mock<IVoiceChannel>();
        voice.Setup(channel => channel.ConnectAsync(It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .Returns(() => { connecting.TrySetResult(); return connection.Task; });
        var attempts = 0;
        voice.Setup(channel => channel.DisconnectAsync()).Returns(() =>
        {
            if (++attempts == 1 && failFirstDisconnect)
            {
                return Task.FromException(new InvalidOperationException("Simulated disconnect failure"));
            }
            disconnected.TrySetResult();
            return Task.CompletedTask;
        });
        var audio = new Mock<IAudioClient>();
        await using var manager = new PlaybackManager(
            Options.Create(new BotOptions { IdleDisconnectSeconds = 1 }), NullLogger<PlaybackManager>.Instance);
        var track = new PlexTrack("Song", "Artist", "Album", null, "http://plex.test/stream");
        manager.Enqueue(1, voice.Object, Mock.Of<IMessageChannel>(), track, "user");
        await connecting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(manager.Stop(1));
        connection.SetResult(audio.Object);
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await manager.LeaveAsync(1);
        voice.Verify(channel => channel.DisconnectAsync(), Times.Exactly(failFirstDisconnect ? 2 : 1));
        audio.Verify(client => client.StopAsync(), Times.Never);
        audio.Verify(client => client.Dispose(), Times.Never);
    }
}
