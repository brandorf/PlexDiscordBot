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

    public string FfmpegPath { get; init; } = "ffmpeg";
}
