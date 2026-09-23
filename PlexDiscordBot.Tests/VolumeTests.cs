using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace PlexDiscordBot.Tests;

public sealed class VolumeTests
{
    [Fact]
    public void VolumeDefaultsToFiftyPercent() => Assert.Equal(50, new BotOptions().VolumePercent);

    [Theory]
    [InlineData(0, "volume=0")]
    [InlineData(25, "volume=0.25")]
    [InlineData(50, "volume=0.5")]
    [InlineData(99, "volume=0.99")]
    public void VolumeFilterUsesInvariantGain(int volume, string expected)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var arguments = PlaybackManager.BuildFfmpegArguments("http://plex.test/track", volume).ToList();
            var filter = arguments.IndexOf("-af");
            Assert.True(filter >= 0);
            Assert.Equal(expected, arguments[filter + 1]);
            Assert.Equal("48000", arguments[arguments.IndexOf("-ar") + 1]);
            Assert.Equal("2", arguments[arguments.IndexOf("-ac") + 1]);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void FullVolumePreservesOriginalArguments()
    {
        const string url = "http://plex.test/track?X-Plex-Token=test";
        Assert.Equal(new[]
        {
            "-hide_banner", "-loglevel", "error", "-nostdin", "-re", "-i", url,
            "-vn", "-ac", "2", "-ar", "48000", "-f", "s16le", "pipe:1"
        }, PlaybackManager.BuildFfmpegArguments(url, 100));
    }

    [Fact]
    public void LoudnessNormalizationCanBeCombinedWithVolume()
    {
        var arguments = PlaybackManager.BuildFfmpegArguments("http://plex.test/track", 50, "Loudness").ToList();

        Assert.Equal("loudnorm=I=-16:LRA=11:TP=-1.5,volume=0.5", arguments[arguments.IndexOf("-af") + 1]);
    }

    [Fact]
    public void UnknownAudioNormalizationIsRejected()
    {
        Assert.Throws<ArgumentException>(() => PlaybackManager.BuildFfmpegArguments(
            "http://plex.test/track", 100, "Unknown"));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(50, true)]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public void ConfigurationBindsAndValidatesVolume(int volume, bool valid)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [nameof(BotOptions.VolumePercent)] = volume.ToString(CultureInfo.InvariantCulture)
        }).Build();
        var options = config.Get<BotOptions>()!;
        Assert.Equal(volume, options.VolumePercent);
        var context = new ValidationContext(options) { MemberName = nameof(BotOptions.VolumePercent) };
        Assert.Equal(valid, Validator.TryValidateProperty(options.VolumePercent, context, new List<ValidationResult>()));
        if (!valid)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => PlaybackManager.BuildFfmpegArguments("http://plex.test/track", volume));
        }
    }
}
