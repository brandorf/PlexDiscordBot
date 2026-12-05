using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace PlexDiscordBot;

internal sealed class YtDlpClient(IOptions<BotOptions> options, ILogger<YtDlpClient> logger)
{
    private const int SearchResultLimit = 5;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(45);

    public const string YouTubeAlbum = "YouTube";

    public static bool TryParseYouTubeUrl(string? input, out Uri url)
    {
        url = null!;
        if (string.IsNullOrWhiteSpace(input)
            || !Uri.TryCreate(input.Trim().Trim('<', '>'), UriKind.Absolute, out var parsed)
            || parsed.Scheme is not ("http" or "https"))
        {
            return false;
        }

        var host = parsed.Host.ToLowerInvariant();
        var isYouTube = host is "youtu.be" or "youtube.com" or "music.youtube.com"
            || host.EndsWith(".youtube.com", StringComparison.Ordinal);
        if (!isYouTube)
        {
            return false;
        }

        url = parsed;
        return true;
    }

    public static IReadOnlyList<string> BuildSearchArguments(string query) =>
    [
        "--no-warnings", "--ignore-config", "--flat-playlist", "--dump-json", "--", $"ytsearch{SearchResultLimit}:{query}"
    ];

    public static IReadOnlyList<string> BuildInfoArguments(string url) =>
        ["--no-warnings", "--ignore-config", "--no-playlist", "--dump-json", "--", url];

    public static IReadOnlyList<string> BuildResolveArguments(string url) =>
        ["--no-warnings", "--ignore-config", "--no-playlist", "-f", "bestaudio/best", "--get-url", "--", url];

    public async Task<IReadOnlyList<PlexTrack>> SearchAsync(string query, CancellationToken cancellationToken)
    {
        var output = await RunAsync(BuildSearchArguments(query), cancellationToken);
        return ParseTracks(output);
    }

    public async Task<PlexTrack?> GetTrackAsync(Uri url, CancellationToken cancellationToken)
    {
        var output = await RunAsync(BuildInfoArguments(url.AbsoluteUri), cancellationToken);
        return ParseTracks(output, url.AbsoluteUri).FirstOrDefault();
    }

    public async Task<string> ResolveStreamUrlAsync(string pageUrl, CancellationToken cancellationToken)
    {
        var output = await RunAsync(BuildResolveArguments(pageUrl), cancellationToken);
        var streamUrl = output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        return string.IsNullOrEmpty(streamUrl)
            ? throw new InvalidOperationException("yt-dlp returned no audio stream URL.")
            : streamUrl;
    }

    internal static IReadOnlyList<PlexTrack> ParseTracks(string json, string? fallbackUrl = null)
    {
        var tracks = new List<PlexTrack>();
        foreach (var line in json.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                var id = GetString(root, "id");
                var pageUrl = fallbackUrl
                    ?? (id is null ? GetString(root, "webpage_url") : $"https://www.youtube.com/watch?v={id}");
                var title = GetString(root, "title");
                if (pageUrl is null || title is null)
                {
                    continue;
                }

                var artist = GetString(root, "artist") ?? GetString(root, "uploader") ?? GetString(root, "channel") ?? "Unknown";
                TimeSpan? duration = root.TryGetProperty("duration", out var value) && value.ValueKind == JsonValueKind.Number
                    && value.GetDouble() > 0
                    ? TimeSpan.FromSeconds(Math.Round(value.GetDouble()))
                    : null;
                tracks.Add(new PlexTrack(title, artist, YouTubeAlbum, duration, string.Empty, pageUrl));
            }
            catch (JsonException)
            {
            }
        }

        return tracks;
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString() : null;

    private async Task<string> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = options.Value.YtDlpPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            try
            {
                if (!process.Start())
                {
                    throw new InvalidOperationException("yt-dlp could not be started.");
                }
            }
            catch (System.ComponentModel.Win32Exception exception)
            {
                throw new InvalidOperationException(
                    $"yt-dlp could not be started ({options.Value.YtDlpPath}). Install yt-dlp or set YT_DLP_PATH.", exception);
            }

            var outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var output = await outputTask;
            var error = await errorTask;
            if (process.ExitCode != 0)
            {
                logger.LogWarning("yt-dlp exited with code {ExitCode}: {Error}", process.ExitCode, Truncate(error));
                throw new InvalidOperationException($"yt-dlp exited with code {process.ExitCode}.");
            }

            return output;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("yt-dlp timed out.");
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }

    private static string Truncate(string value) =>
        value.Length <= 500 ? value : value[..500] + string.Create(CultureInfo.InvariantCulture, $"... ({value.Length} chars)");
}
