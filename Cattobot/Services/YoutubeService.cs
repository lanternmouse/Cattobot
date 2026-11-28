using System.Text.RegularExpressions;
using System.Web;
using Cattobot.Services.Abstractions;
using Microsoft.Extensions.Caching.Memory;
using YoutubeExplode;
using YoutubeExplode.Common;
using YoutubeExplode.Playlists;
using YoutubeExplode.Search;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.Streams;

namespace Cattobot.Services;

public partial class YoutubeService(IMemoryCache cache) : IYoutubeService
{
    private const int TargetBitrateKbps = 128;

    private readonly YoutubeClient _youtube = new();

    private static readonly HttpClient Http = new();
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    private const string YoutubeSearchUrl =
        "https://suggestqueries-clients6.youtube.com/complete/search?ds=yt&hl=en&gl=nl&client=youtube&gs_ri=youtube&tok=&h=180&w=320&ytvs=1&gs_id=5&q={0}&cp={1}";

    public async Task<string> GetAudioStreamUrl(string url, CancellationToken ct)
    {
        await _semaphore.WaitAsync(ct);
        
        var videoId = VideoId.Parse(url);
        var cacheKey = $"yt:audio:{videoId}";

        if (cache.TryGetValue(cacheKey, out string? cached) && !string.IsNullOrEmpty(cached))
        {
            _semaphore.Release();
            return cached;
        }

        try
        {
            var manifest = await _youtube.Videos.Streams.GetManifestAsync(videoId, ct);
            var audio = manifest.GetAudioOnlyStreams().ToList();

            // Prefer Opus near 128 kbps: small download, cheap to decode.
            var stream = audio
                             .Where(s => s.AudioCodec.Contains("opus", StringComparison.OrdinalIgnoreCase))
                             .OrderBy(BitrateDistance)
                             .FirstOrDefault()
                         ?? audio.OrderBy(BitrateDistance).FirstOrDefault()
                         ?? throw new InvalidOperationException("No audio-only streams found for this video");

            cache.Set(cacheKey, stream.Url, GetCacheExpiration(stream.Url));
            return stream.Url;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task<Video> GetYoutubeVideoInfo(string uri, CancellationToken ct = default)
        => await _youtube.Videos.GetAsync(uri, ct);

    public async Task<(Playlist playlist, IReadOnlyList<PlaylistVideo> items)> GetPlaylistVideos(string url, 
        int limit = 100, CancellationToken ct = default)
    {
        var playlist = await _youtube.Playlists.GetAsync(url, ct);
        var items = await _youtube.Playlists.GetVideosAsync(PlaylistId.Parse(url), ct).CollectAsync(limit);
        return (playlist, items);
    }

    public async Task<string> GetYoutubeSearchResult(string query, CancellationToken ct = default)
    {
        await foreach (var result in _youtube.Search.GetResultsAsync(query, ct))
        {
            switch (result)
            {
                case VideoSearchResult video:
                    return video.Url;
                case PlaylistSearchResult playlist:
                    return playlist.Url;
            }
        }

        throw new InvalidOperationException($"Nothing found for \"{query}\"");
    }

    public async Task<IEnumerable<string>> GetYoutubeSearchSuggestions(string query)
    {
        var response = await Http.GetAsync(string.Format(YoutubeSearchUrl, Uri.EscapeDataString(query), query.Length));
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync();

        return SearchSuggestionRegex().Matches(body)
            .Select(m => Regex.Unescape(m.Groups[1].Value));
    }

    private static double BitrateDistance(IStreamInfo s)
        => Math.Abs(s.Bitrate.KiloBitsPerSecond - TargetBitrateKbps);

    private static DateTimeOffset GetCacheExpiration(string streamUrl)
    {
        var query = HttpUtility.ParseQueryString(new Uri(streamUrl).Query);

        if (long.TryParse(query["expire"], out var unix))
            return DateTimeOffset.FromUnixTimeSeconds(unix).AddMinutes(-5); // safety margin

        return DateTimeOffset.UtcNow.AddMinutes(30);
    }

    [GeneratedRegex(@"\[""([^""]+)""")]
    private static partial Regex SearchSuggestionRegex();
}