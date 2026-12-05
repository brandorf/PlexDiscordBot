using System.ComponentModel.DataAnnotations;

namespace PlexDiscordBot;

internal sealed class BotOptions
{
    [Required]
    public string DiscordToken { get; init; } = string.Empty;

    [Required, Url]
    public string PlexBaseUrl { get; init; } = string.Empty;

    [Required]
    public string PlexToken { get; init; } = string.Empty;

    public string? PlexMusicSectionId { get; init; }

    public ulong? DiscordGuildId { get; init; }

    [Required, MinLength(1), MaxLength(3)]
    public string CommandPrefix { get; init; } = "?";

    [Required]
    public string FfmpegPath { get; init; } = "ffmpeg";

    [Required]
    public string YtDlpPath { get; init; } = "yt-dlp";

    [Range(0, 100)]
    public int VolumePercent { get; init; } = 50;

    [AllowedValues("Off", "Loudness")]
    public string AudioNormalization { get; init; } = "Off";

    /// <summary>
    ///     How long the bot stays in a voice channel with nothing playing and an empty queue
    ///     before disconnecting. Set to zero or -1 to stay connected indefinitely.
    /// </summary>
    [Range(-1, 86_400)]
    public int IdleDisconnectSeconds { get; init; } = 300;
}
