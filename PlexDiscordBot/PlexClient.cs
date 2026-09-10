using System.Globalization;
using System.Xml.Linq;
using Microsoft.Extensions.Options;

namespace PlexDiscordBot;

internal sealed class PlexClient(HttpClient httpClient, IOptions<BotOptions> options)
{
    private const int PageSize = 100;
    private readonly BotOptions _options = options.Value;
    private readonly SemaphoreSlim _playlistCacheLock = new(1, 1);
    private IReadOnlyList<PlexPlaylist>? _playlistCache;
    private DateTimeOffset _playlistCacheExpiresAt;

    public async Task<PlexTrack?> SearchBestTrackAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        var results = await SearchTracksAsync(query, cancellationToken);
        return results.FirstOrDefault()?.Track;
    }

    public async Task<IReadOnlyList<PlexTrackMatch>> SearchTracksAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        var searchPath = string.IsNullOrWhiteSpace(_options.PlexMusicSectionId)
            ? "search"
            : $"library/sections/{Uri.EscapeDataString(_options.PlexMusicSectionId)}/search";
        var requestUri = $"{searchPath}?type=10&limit=50&query={Uri.EscapeDataString(query)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.Add("X-Plex-Container-Start", "0");
        request.Headers.Add("X-Plex-Container-Size", "50");
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
        var document = await XDocument.LoadAsync(content, LoadOptions.None, cancellationToken);
        var tracks = document.Descendants("Track")
            .Select(ParseTrack)
            .OfType<PlexTrack>()
            .DistinctBy(track => track.StreamUrl)
            .Take(50)
            .ToArray();

        return tracks
            .Select((track, index) => new
            {
                Match = new PlexTrackMatch(track, CalculateConfidence(query, track)),
                PlexOrder = index
            })
            .OrderByDescending(result => result.Match.Confidence)
            .ThenBy(result => result.PlexOrder)
            .Take(5)
            .Select(result => result.Match)
            .ToArray();
    }

    public async Task<IReadOnlyList<PlexPlaylist>> GetAudioPlaylistsAsync(
        CancellationToken cancellationToken = default)
    {
        if (_playlistCache is not null && DateTimeOffset.UtcNow < _playlistCacheExpiresAt)
        {
            return _playlistCache;
        }

        await _playlistCacheLock.WaitAsync(cancellationToken);
        try
        {
            if (_playlistCache is not null && DateTimeOffset.UtcNow < _playlistCacheExpiresAt)
            {
                return _playlistCache;
            }

            var playlists = new List<PlexPlaylist>();
            var start = 0;
            while (true)
            {
                var document = await GetPageAsync("playlists?playlistType=audio", start, cancellationToken);
                var page = document.Descendants("Playlist")
                    .Where(element => string.Equals(
                        (string?)element.Attribute("playlistType"),
                        "audio",
                        StringComparison.OrdinalIgnoreCase))
                    .Select(element => new PlexPlaylist(
                        (string?)element.Attribute("ratingKey") ?? string.Empty,
                        (string?)element.Attribute("title") ?? "Untitled playlist",
                        (int?)element.Attribute("leafCount") ?? 0,
                        (bool?)element.Attribute("smart") ?? false))
                    .Where(playlist => !string.IsNullOrWhiteSpace(playlist.RatingKey))
                    .ToArray();

                playlists.AddRange(page);
                if (!HasNextPage(document, start, page.Length))
                {
                    break;
                }

                start += page.Length;
            }

            _playlistCache = playlists
                .OrderBy(playlist => playlist.Title, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            _playlistCacheExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1);
            return _playlistCache;
        }
        finally
        {
            _playlistCacheLock.Release();
        }
    }

    public async Task<PlexPlaylist?> FindAudioPlaylistAsync(
        string identifier,
        CancellationToken cancellationToken = default)
    {
        var playlists = await GetAudioPlaylistsAsync(cancellationToken);
        return playlists.FirstOrDefault(playlist => playlist.RatingKey == identifier)
            ?? playlists.FirstOrDefault(playlist => string.Equals(
                playlist.Title,
                identifier,
                StringComparison.OrdinalIgnoreCase));
    }

    public async Task<IReadOnlyList<PlexTrack>> GetPlaylistTracksAsync(
        string ratingKey,
        CancellationToken cancellationToken = default)
    {
        var tracks = new List<PlexTrack>();
        var start = 0;
        var requestUri = $"playlists/{Uri.EscapeDataString(ratingKey)}/items";

        while (true)
        {
            var document = await GetPageAsync(requestUri, start, cancellationToken);
            var pageElements = document.Descendants("Track").ToArray();
            tracks.AddRange(pageElements.Select(ParseTrack).OfType<PlexTrack>());

            if (!HasNextPage(document, start, pageElements.Length))
            {
                break;
            }

            start += pageElements.Length;
        }

        return tracks;
    }

    private async Task<XDocument> GetPageAsync(
        string requestUri,
        int start,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.Add("X-Plex-Container-Start", start.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add("X-Plex-Container-Size", PageSize.ToString(CultureInfo.InvariantCulture));

        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await XDocument.LoadAsync(content, LoadOptions.None, cancellationToken);
    }

    private static bool HasNextPage(XDocument document, int start, int pageCount)
    {
        if (pageCount == 0)
        {
            return false;
        }

        var container = document.Root;
        var total = (int?)container?.Attribute("totalSize")
            ?? (int?)container?.Attribute("size")
            ?? pageCount;
        return start + pageCount < total;
    }

    private PlexTrack? ParseTrack(XElement track)
    {
        var partKey = track.Descendants("Part")
            .Select(part => (string?)part.Attribute("key"))
            .FirstOrDefault(key => !string.IsNullOrWhiteSpace(key));
        if (partKey is null)
        {
            return null;
        }

        var title = (string?)track.Attribute("title") ?? "Unknown title";
        var artist = (string?)track.Attribute("grandparentTitle") ?? "Unknown artist";
        var album = (string?)track.Attribute("parentTitle") ?? "Unknown album";
        var durationText = (string?)track.Attribute("duration");
        var duration = long.TryParse(durationText, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds)
            ? TimeSpan.FromMilliseconds(milliseconds)
            : (TimeSpan?)null;

        var streamUrl = new Uri(httpClient.BaseAddress!, partKey.TrimStart('/'));
        var separator = string.IsNullOrEmpty(streamUrl.Query) ? "?" : "&";
        var authenticatedUrl = $"{streamUrl}{separator}X-Plex-Token={Uri.EscapeDataString(_options.PlexToken)}";
        return new PlexTrack(title, artist, album, duration, authenticatedUrl);
    }

    private static double CalculateConfidence(string query, PlexTrack track)
    {
        var normalizedQuery = Normalize(query);
        var normalizedTitle = Normalize(track.Title);
        var normalizedArtist = Normalize(track.Artist);
        var combined = $"{normalizedArtist} {normalizedTitle}".Trim();

        if (normalizedQuery == combined || normalizedQuery == $"{normalizedTitle} {normalizedArtist}".Trim())
        {
            return 1;
        }

        if (normalizedQuery == normalizedTitle)
        {
            return 0.96;
        }

        var queryWords = normalizedQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (queryWords.Length == 0)
        {
            return 0;
        }

        if (normalizedQuery == normalizedArtist)
        {
            return 0.92;
        }

        var searchableWords = combined.Split(
            ' ',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
        var matchedWords = queryWords.Count(searchableWords.Contains);
        var coverage = (double)matchedWords / queryWords.Length;
        if (queryWords.Length == 1)
        {
            return coverage * 0.75;
        }

        if (coverage == 1)
        {
            return 0.93;
        }

        if (combined.Contains(normalizedQuery, StringComparison.Ordinal))
        {
            return 0.9;
        }

        return coverage * 0.8;
    }

    private static string Normalize(string value)
    {
        var characters = value
            .ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) ? character : ' ')
            .ToArray();
        return string.Join(' ', new string(characters)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}

internal sealed record PlexPlaylist(string RatingKey, string Title, int TrackCount, bool IsSmart);

internal sealed record PlexTrackMatch(PlexTrack Track, double Confidence);

internal sealed record PlexTrack(
    string Title,
    string Artist,
    string Album,
    TimeSpan? Duration,
    string StreamUrl);
