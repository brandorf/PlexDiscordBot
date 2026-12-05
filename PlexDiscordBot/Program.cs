using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using PlexDiscordBot;

var builder = Host.CreateApplicationBuilder(args);

var localConfigPath = Path.Combine(AppContext.BaseDirectory, "botsettings.json");
builder.Configuration
    .AddJsonFile(localConfigPath, optional: true, reloadOnChange: true)
    .AddEnvironmentVariables();

var environmentAliases = new Dictionary<string, string?>
{
    [nameof(BotOptions.DiscordToken)] = Environment.GetEnvironmentVariable("DISCORD_TOKEN"),
    [nameof(BotOptions.DiscordGuildId)] = Environment.GetEnvironmentVariable("DISCORD_GUILD_ID"),
    [nameof(BotOptions.PlexBaseUrl)] = Environment.GetEnvironmentVariable("PLEX_BASE_URL"),
    [nameof(BotOptions.PlexToken)] = Environment.GetEnvironmentVariable("PLEX_TOKEN"),
    [nameof(BotOptions.PlexMusicSectionId)] = Environment.GetEnvironmentVariable("PLEX_MUSIC_SECTION_ID"),
    [nameof(BotOptions.CommandPrefix)] = Environment.GetEnvironmentVariable("COMMAND_PREFIX"),
    [nameof(BotOptions.FfmpegPath)] = Environment.GetEnvironmentVariable("FFMPEG_PATH"),
    [nameof(BotOptions.YtDlpPath)] = Environment.GetEnvironmentVariable("YT_DLP_PATH"),
    [nameof(BotOptions.VolumePercent)] = Environment.GetEnvironmentVariable("VOLUME_PERCENT"),
    [nameof(BotOptions.AudioNormalization)] = Environment.GetEnvironmentVariable("AUDIO_NORMALIZATION"),
    [nameof(BotOptions.IdleDisconnectSeconds)] = Environment.GetEnvironmentVariable("IDLE_DISCONNECT_SECONDS")
};
builder.Configuration.AddInMemoryCollection(
    environmentAliases.Where(pair => !string.IsNullOrWhiteSpace(pair.Value)));

builder.Services
    .AddOptions<BotOptions>()
    .Bind(builder.Configuration)
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddSingleton(new DiscordSocketClient(new DiscordSocketConfig
{
    GatewayIntents = GatewayIntents.Guilds
        | GatewayIntents.GuildVoiceStates
        | GatewayIntents.GuildMessages
        | GatewayIntents.MessageContent,
    ConnectionTimeout = 30_000,
    LogGatewayIntentWarnings = false,
    // Discord requires the DAVE end-to-end encryption protocol for voice; disabling it
    // makes the voice websocket close with 4017 "E2EE/DAVE protocol required".
    // The native libdave library is shipped alongside the app by the Dockerfile.
    EnableVoiceDaveEncryption = true
}));
builder.Services.AddHttpClient<PlexClient>((services, client) =>
{
    var options = services.GetRequiredService<IOptions<BotOptions>>().Value;
    client.BaseAddress = new Uri(options.PlexBaseUrl.TrimEnd('/') + "/");
    client.DefaultRequestHeaders.Add("X-Plex-Token", options.PlexToken);
    client.DefaultRequestHeaders.Add("X-Plex-Product", "Plex Discord Bot");
    client.DefaultRequestHeaders.Add("X-Plex-Version", "1.0.0");
    client.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddSingleton<YtDlpClient>();
builder.Services.AddSingleton<PlaybackManager>();
builder.Services.AddHostedService<DiscordBotService>();

await builder.Build().RunAsync();
