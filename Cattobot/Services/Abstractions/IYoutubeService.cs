using YoutubeExplode.Playlists;
using YoutubeExplode.Videos;

namespace Cattobot.Services.Abstractions;

public interface IYoutubeService
{
    Task<string> GetAudioStreamUrl(string url, CancellationToken ct);

    Task<Video> GetYoutubeVideoInfo(string uri, CancellationToken ct = default);

    Task<(Playlist playlist, IReadOnlyList<PlaylistVideo> items)> GetPlaylistVideos(string url,
        int limit = 100, CancellationToken ct = default);

    Task<string> GetYoutubeSearchResult(string query, CancellationToken ct = default);
    Task<IEnumerable<string>> GetYoutubeSearchSuggestions(string query);
}