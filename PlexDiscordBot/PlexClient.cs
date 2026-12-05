using System.Globalization;
using System.Xml.Linq;
using Microsoft.Extensions.Options;

namespace PlexDiscordBot;

internal sealed class PlexClient(HttpClient httpClient, IOptions<BotOptions> options)
{
    private const int PageSize = 100;
    private const int MaxSearchWords = 16;
    private const int MaxFragmentPages = 5;
    private const int MaxParallelTermSearches = 4;
    private const double AutoPlayConfidence = 0.93;
    private readonly SemaphoreSlim _searchLock = new(2, 2);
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
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0)
        {
            return [];
        }

        if (words.Length > MaxSearchWords)
        {
            throw new ArgumentException($"Search queries must contain at most {MaxSearchWords} words.", nameof(query));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        cancellationToken = timeout.Token;
        await _searchLock.WaitAsync(cancellationToken);
        try
        {
            var interpretations = BuildInterpretations(words);
            var searchTerms = interpretations
                .Select(interpretation => interpretation.TitleText)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var results = new (IReadOnlyList<PlexTrack> Tracks, bool Complete)[searchTerms.Length];
            await Parallel.ForEachAsync(
                Enumerable.Range(0, searchTerms.Length),
                new ParallelOptions { MaxDegreeOfParallelism = MaxParallelTermSearches, CancellationToken = cancellationToken },
                async (index, token) =>
                {
                    // Fragments like "me" can match most of a library; the full query is never capped.
                    var maxPages = index == 0 ? (int?)null : MaxFragmentPages;
                    results[index] = await SearchRawAsync(searchTerms[index], maxPages, token);
                });

            var candidates = new Dictionary<string, PlexTrack>();
            var truncated = results.Any(result => !result.Complete);
            foreach (var track in results.SelectMany(result => result.Tracks))
            {
                candidates.TryAdd(track.StreamUrl, track);
            }
            var normalizedInterpretations = interpretations.Select(item => new QueryInterpretation(
                item.ArtistText is null ? null : Normalize(item.ArtistText), Normalize(item.TitleText))).ToArray();

            return candidates.Values
                .Select((track, index) => new
                {
                    Track = track,
                    Title = Normalize(track.Title),
                    Artist = Normalize(track.Artist),
                    Album = Normalize(track.Album),
                    PlexOrder = index
                })
                .Select(result =>
                {
                    var confidence = normalizedInterpretations.Max(interpretation =>
                        CalculateConfidence(interpretation, result.Title, result.Artist, result.Album));
                    // Truncated results could hide a competing match, so never auto-play.
                    if (truncated)
                    {
                        confidence = Math.Min(confidence, AutoPlayConfidence - 0.01);
                    }
                    return new { Match = new PlexTrackMatch(result.Track, confidence), result.PlexOrder };
                })
                .Where(result => result.Match.Confidence > 0)
                .OrderByDescending(result => result.Match.Confidence)
                .ThenBy(result => result.PlexOrder)
                .Take(5)
                .Select(result => result.Match)
                .ToArray();
        }
        finally
        {
            _searchLock.Release();
        }
    }

    private async Task<(IReadOnlyList<PlexTrack> Tracks, bool Complete)> SearchRawAsync(
        string query,
        int? maxPages,
        CancellationToken cancellationToken)
    {
        var searchPath = string.IsNullOrWhiteSpace(_options.PlexMusicSectionId)
            ? "search"
            : $"library/sections/{Uri.EscapeDataString(_options.PlexMusicSectionId)}/search";
        var requestUri = $"{searchPath}?type=10&query={Uri.EscapeDataString(query)}";
        var tracks = new List<PlexTrack>();
        var seen = new HashSet<string>();
        var start = 0;
        while (true)
        {
            var document = await GetPageAsync(requestUri, start, cancellationToken);
            var page = document.Descendants("Track").ToArray();
            var fingerprint = string.Join('|', page.Select(element =>
                (string?)element.Attribute("ratingKey") ?? (string?)element.Descendants("Part").FirstOrDefault()?.Attribute("key")));
            if (page.Length > 0 && !seen.Add(fingerprint))
            {
                throw new InvalidOperationException("Plex returned a repeated search page; refusing to rank incomplete results.");
            }
            tracks.AddRange(page.Select(ParseTrack).OfType<PlexTrack>());
            if (!HasNextPage(document, start, page.Length))
            {
                return (tracks, true);
            }
            if (seen.Count >= maxPages)
            {
                return (tracks, false);
            }
            start += page.Length;
        }
    }

    private static IReadOnlyList<QueryInterpretation> BuildInterpretations(string[] words)
    {
        var interpretations = new List<QueryInterpretation>
        {
            new(null, string.Join(' ', words))
        };

        if (words.Length < 2)
        {
            return interpretations;
        }

        for (var split = 1; split < words.Length; split++)
        {
            var left = string.Join(' ', words.Take(split));
            var right = string.Join(' ', words.Skip(split));

            // "pink floyd sorrow" (artist first) and "sorrow pink floyd" (title first).
            interpretations.Add(new QueryInterpretation(left, right));
            interpretations.Add(new QueryInterpretation(right, left));
        }

        return interpretations;
    }

    private static double CalculateConfidence(QueryInterpretation interpretation, string normalizedTitle, string normalizedArtist, string normalizedAlbum)
    {
        var queryTitle = interpretation.TitleText;

        if (interpretation.ArtistText is null)
        {
            var combined = $"{normalizedArtist} {normalizedTitle}".Trim();
            if (queryTitle == combined || queryTitle == $"{normalizedTitle} {normalizedArtist}".Trim())
            {
                return 1;
            }

            if (queryTitle == normalizedTitle)
            {
                return 0.96;
            }

            var queryWords = queryTitle.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (queryWords.Length == 0)
            {
                return 0;
            }

            if (queryTitle == normalizedArtist)
            {
                return 0.92;
            }
            if (queryTitle == normalizedAlbum)
            {
                return 0.9;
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

            if (combined.Contains(queryTitle, StringComparison.Ordinal))
            {
                return 0.9;
            }

            return 0;
        }

        // Artist and title were supplied separately, so both halves have to line up before
        // this interpretation is worth anything.
        var queryArtist = interpretation.ArtistText;
        var artistScore = ScoreField(queryArtist, normalizedArtist);
        var titleScore = ScoreField(queryTitle, normalizedTitle);
        if (artistScore == 0 || titleScore == 0)
        {
            return 0;
        }

        if (artistScore == 1 && titleScore == 1)
        {
            return 1;
        }

        return 0.6 + (0.35 * artistScore * titleScore);
    }

    private static double ScoreField(string query, string value)
    {
        if (query.Length == 0 || value.Length == 0)
        {
            return 0;
        }

        if (query == value)
        {
            return 1;
        }

        if (($" {value} ").Contains($" {query} ", StringComparison.Ordinal))
        {
            return 0.85;
        }

        var queryWords = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var valueWords = value
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet();
        if (queryWords.Length == 0)
        {
            return 0;
        }

        var matched = queryWords.Count(valueWords.Contains);
        return matched == queryWords.Length ? 0.8 : 0;
    }

    private sealed record QueryInterpretation(string? ArtistText, string TitleText);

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
                var elements = document.Descendants("Playlist").ToArray();
                var page = elements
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
                if (!HasNextPage(document, start, elements.Length))
                {
                    break;
                }

                start += elements.Length;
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

        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await XDocument.LoadAsync(content, LoadOptions.None, cancellationToken);
    }

    private static bool HasNextPage(XDocument document, int start, int pageCount)
    {
        var total = (int?)document.Root?.Attribute("totalSize");
        if (pageCount == 0 && total is { } expected && start < expected)
        {
            throw new InvalidOperationException("Plex ended pagination before all advertised results were returned.");
        }
        if (pageCount == 0)
        {
            return false;
        }

        return total is { } totalSize ? start + pageCount < totalSize : pageCount == PageSize;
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
    string StreamUrl,
    string? SourceUrl = null);
