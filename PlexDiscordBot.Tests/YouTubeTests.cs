using Xunit;

namespace PlexDiscordBot.Tests;

public sealed class YouTubeTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=abc", true)]
    [InlineData("https://youtu.be/abc", true)]
    [InlineData("<https://music.youtube.com/watch?v=abc>", true)]
    [InlineData("https://notyoutube.com/watch?v=abc", false)]
    [InlineData("https://evil.test/?u=youtube.com", false)]
    [InlineData("pink floyd sorrow", false)]
    public void DetectsYouTubeUrls(string input, bool expected) =>
        Assert.Equal(expected, YtDlpClient.TryParseYouTubeUrl(input, out _));

    [Fact]
    public void ParsesSearchResultsAndSkipsInvalidLines()
    {
        var json = "{\"id\":\"abc\",\"title\":\"Song\",\"uploader\":\"Band\",\"duration\":125.4}\nnot json\n{\"id\":\"x\"}";
        var track = Assert.Single(YtDlpClient.ParseTracks(json));
        Assert.Equal("Song", track.Title);
        Assert.Equal("Band", track.Artist);
        Assert.Equal("https://www.youtube.com/watch?v=abc", track.SourceUrl);
        Assert.Equal(TimeSpan.FromSeconds(125), track.Duration);
    }

    [Fact]
    public void ArgumentsTerminateOptionsBeforeUserInput()
    {
        Assert.Equal("--", YtDlpClient.BuildSearchArguments("--exec foo")[^2]);
        Assert.Equal("--", YtDlpClient.BuildResolveArguments("-x")[^2]);
    }
}
