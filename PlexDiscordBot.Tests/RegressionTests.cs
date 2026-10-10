using System.Net;
using System.Xml.Linq;
using Discord;
using Discord.Audio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace PlexDiscordBot.Tests;

public sealed class RegressionTests
{
    [Theory]
    [InlineData("pink floyd sorrow", "Pink Floyd", "Sorrow")]
    [InlineData("sorrow pink floyd", "Pink Floyd", "Sorrow")]
    [InlineData("the jimi hendrix experience voodoo child", "The Jimi Hendrix Experience", "Voodoo Child")]
    [InlineData("voodoo child the jimi hendrix experience", "The Jimi Hendrix Experience", "Voodoo Child")]
    [InlineData("pink floyd shine on you crazy diamond", "Pink Floyd", "Shine On You Crazy Diamond")]
    [InlineData("shine on you crazy diamond pink floyd", "Pink Floyd", "Shine On You Crazy Diamond")]
    public async Task SearchFindsArtistAndTitleInEitherOrder(string query, string artist, string title)
    {
        using var handler = new PlexHandler(title, artist, false);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://plex.test/") };
        var client = new PlexClient(http, Options.Create(new BotOptions { PlexToken = "test-token" }));
        var results = await client.SearchTracksAsync(query);
        var match = Assert.Single(results);
        Assert.Equal(artist, match.Track.Artist);
        Assert.Equal(1d, match.Confidence);
        Assert.Contains(title.ToLowerInvariant(), handler.Terms.Select(term => term.ToLowerInvariant()));
    }

    [Fact]
    public async Task SearchReadsBeyondFirstPageAndRejectsWrongArtist()
    {
        using var handler = new PlexHandler("Sorrow", "Pink Floyd", true);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://plex.test/") };
        var client = new PlexClient(http, Options.Create(new BotOptions { PlexToken = "test-token" }));
        var result = Assert.Single(await client.SearchTracksAsync("pink floyd sorrow"));
        Assert.Equal("Pink Floyd", result.Track.Artist);
        Assert.Contains(100, handler.Starts);
    }

    [Fact]
    public async Task TitleOnlyExactMatchRetainsHighConfidence()
    {
        using var handler = new PlexHandler("Sorrow", "Pink Floyd", false);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://plex.test/") };
        var client = new PlexClient(http, Options.Create(new BotOptions { PlexToken = "test-token" }));
        Assert.Equal(0.96, Assert.Single(await client.SearchTracksAsync("sorrow")).Confidence);
        await Assert.ThrowsAsync<ArgumentException>(() => client.SearchTracksAsync(string.Join(' ', Enumerable.Repeat("word", 17))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncompleteOrRepeatedPagesDoNotProduceSearchResults(bool repeat)
    {
        using var handler = new BrokenPageHandler(repeat);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://plex.test/") };
        var client = new PlexClient(http, Options.Create(new BotOptions { PlexToken = "test-token" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SearchTracksAsync("sorrow"));
    }

    [Fact]
    public async Task CanceledSearchDoesNotHoldConcurrencySlot()
    {
        using var handler = new PlexHandler("Sorrow", "Pink Floyd", false);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://plex.test/") };
        var client = new PlexClient(http, Options.Create(new BotOptions { PlexToken = "test-token" }));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SearchTracksAsync("sorrow", canceled.Token));
        Assert.Single(await client.SearchTracksAsync("sorrow"));
    }

    [Fact]
    public void CredentialsAreRemovedFromFullAndPartialUrls()
    {
        const string url = "http://plex.test/stream?X-Plex-Token=secret%2Bvalue";
        var result = SafeText.RedactStreamCredentials($"Failed {url}; secret+value; X-Plex-Token=other-secret", url);
        Assert.DoesNotContain("secret", result);
        Assert.Contains("[redacted]", result);
    }

    [Fact]
    public void ResponsesFitDiscordLimitWithoutSplittingSurrogates()
    {
        var result = SafeText.Message(new string('x', 1987) + char.ConvertFromUtf32(0x1F600) + new string('x', 100));
        Assert.True(result.Length <= 2000);
        Assert.EndsWith("[truncated]", result);
        Assert.Equal("short", SafeText.Message("short"));
    }

    [Theory]
    [InlineData("?play sorrow", true)]
    [InlineData("?PLAY sorrow", true)]
    [InlineData("?why", false)]
    [InlineData("?playback", false)]
    [InlineData("ordinary message", false)]
    public void CleanupRecognizesOnlyKnownCommands(string content, bool expected) =>
        Assert.Equal(expected, DiscordBotService.IsKnownCommand(content, "?"));

    [Fact]
    public async Task PauseCanResumeAndCancelWithoutBlocking()
    {
        var gate = new AsyncPauseGate();
        gate.Reset();
        var waiting = gate.WaitAsync(CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        gate.Set();
        await waiting.WaitAsync(TimeSpan.FromSeconds(2));
        gate.Reset();
        using var cancellation = new CancellationTokenSource();
        var canceled = gate.WaitAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
    }

    [Fact]
    public async Task LeavingRejectsEnqueueUntilOldConnectionIsDisposed()
    {
        var connected = new TaskCompletionSource<IAudioClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var voice = new Mock<IVoiceChannel>();
        voice.Setup(channel => channel.ConnectAsync(It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .Returns(() => { started.TrySetResult(); return connected.Task; });
        var audio = new Mock<IAudioClient>();
        audio.Setup(client => client.StopAsync()).Returns(Task.CompletedTask);
        var text = new Mock<IMessageChannel>();
        await using var manager = new PlaybackManager(Options.Create(new BotOptions()), NullLogger<PlaybackManager>.Instance);
        var track = new PlexTrack("Song", "Artist", "Album", null, "http://plex.test/stream");
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => manager.Enqueue(1, voice.Object, text.Object, track, "user"))));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var leaving = manager.LeaveAsync(1);
        Assert.Throws<InvalidOperationException>(() => manager.Enqueue(1, voice.Object, text.Object, track, "user"));
        connected.SetResult(audio.Object);
        Assert.True(await leaving.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(manager.GetStatus(1));
        voice.Verify(channel => channel.ConnectAsync(It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Once);
        voice.Verify(channel => channel.DisconnectAsync(), Times.Once);
        audio.Verify(client => client.Dispose(), Times.Never);
    }

    [Theory]
    [InlineData(64000, 64000)]
    [InlineData(96000, 96000)]
    [InlineData(128000, 128000)]
    [InlineData(256000, 256000)]
    [InlineData(384000, 384000)]
    [InlineData(512000, 384000)]
    public void MusicStreamUsesChannelBitrate(int channelBitrate, int expected)
    {
        var voice = new Mock<IVoiceChannel>();
        voice.SetupGet(channel => channel.Bitrate).Returns(channelBitrate);
        var audio = new Mock<IAudioClient>();
        PlaybackManager.CreateMusicStream(audio.Object, voice.Object, NullLogger.Instance);
        audio.Verify(client => client.CreatePCMStream(AudioApplication.Music, expected, 1000, 30), Times.Once);
    }

    [Fact]
    public void MusicStreamRechecksBitrateForEachTrack()
    {
        var voice = new Mock<IVoiceChannel>();
        voice.SetupSequence(channel => channel.Bitrate).Returns(384000).Returns(64000);
        var audio = new Mock<IAudioClient>();
        PlaybackManager.CreateMusicStream(audio.Object, voice.Object, NullLogger.Instance);
        PlaybackManager.CreateMusicStream(audio.Object, voice.Object, NullLogger.Instance);
        audio.Verify(client => client.CreatePCMStream(AudioApplication.Music, 384000, 1000, 30), Times.Once);
        audio.Verify(client => client.CreatePCMStream(AudioApplication.Music, 64000, 1000, 30), Times.Once);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void MusicStreamRejectsMissingBitrate(int bitrate)
    {
        var voice = new Mock<IVoiceChannel>();
        voice.SetupGet(channel => channel.Bitrate).Returns(bitrate);
        Assert.Throws<InvalidOperationException>(() => PlaybackManager.CreateMusicStream(
            Mock.Of<IAudioClient>(), voice.Object, NullLogger.Instance));
    }

    private sealed class BrokenPageHandler(bool repeat) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var start = int.Parse(request.Headers.GetValues("X-Plex-Container-Start").Single());
            var root = new XElement("MediaContainer", new XAttribute("totalSize", 2));
            if (start == 0 || repeat)
            {
                root.Add(new XElement("Track", new XAttribute("title", "Sorrow"),
                    new XAttribute("grandparentTitle", "Pink Floyd"),
                    new XElement("Media", new XElement("Part", new XAttribute("key", "/same")))));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(root.ToString()) });
        }
    }

    private sealed class PlexHandler(string title, string artist, bool paginate) : HttpMessageHandler
    {
        public List<string> Terms { get; } = [];
        public List<int> Starts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = request.RequestUri!.Query.TrimStart('?').Split('&')
                .Select(item => item.Split('=', 2)).ToDictionary(item => item[0], item => Uri.UnescapeDataString(item[1]));
            var term = query["query"];
            var start = int.Parse(request.Headers.GetValues("X-Plex-Container-Start").Single());
            lock (Terms)
            {
                Terms.Add(term);
                Starts.Add(start);
            }
            var root = new XElement("MediaContainer", new XAttribute("size", 0));
            if (string.Equals(term, title, StringComparison.OrdinalIgnoreCase))
            {
                var total = paginate ? 101 : 1;
                root.SetAttributeValue("totalSize", total);
                if (paginate && start == 0)
                {
                    for (var i = 0; i < 100; i++) root.Add(Track("Other Band", i));
                }
                else if (start < total) root.Add(Track(artist, 100));
                root.SetAttributeValue("size", root.Elements().Count());
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(root.ToString()) });
        }

        private XElement Track(string trackArtist, int key) => new("Track",
            new XAttribute("title", title), new XAttribute("grandparentTitle", trackArtist),
            new XAttribute("parentTitle", "Album"),
            new XElement("Media", new XElement("Part", new XAttribute("key", $"/stream/{key}"))));
    }
}
