using Cattobot.Db.Models;
using Cattobot.Models;
using Cattobot.Services.Abstractions;
using Microsoft.Extensions.Logging;
using YoutubeExplode.Common;
using YoutubeExplode.Playlists;
using YoutubeExplode.Videos;

namespace Cattobot.Services;

public class TrackQueueService(
    ITrackQueueRepository queueRepo,
    ITrackRepository trackRepo,
    IYoutubeService youtubeService,
    ILogger<TrackQueueService> logger)
    : ITrackQueueService
{
    private const int MaxPlaylistItems = 100;

    public async Task<EnqueueResult> EnqueueFromQuery(ulong guildId, ulong userId, string query,
        CancellationToken ct = default)
    {
        query = query.Trim();

        var url = Uri.IsWellFormedUriString(query, UriKind.Absolute)
            ? query
            : await youtubeService.GetYoutubeSearchResult(query, ct);

        var queue = await queueRepo.GetOrCreate(guildId, ct);

        var isPlaylist = VideoId.TryParse(url) is null && PlaylistId.TryParse(url) is not null;

        List<TrackDb> tracks;
        Playlist? playlist = null;

        if (isPlaylist)
        {
            var playlistResult = await youtubeService.GetPlaylistVideos(url, MaxPlaylistItems, ct);
            if (playlistResult.items.Count == 0)
                throw new InvalidOperationException("The playlist is empty or unavailable");

            tracks = playlistResult.items.Select(ToTrack).ToList();
            playlist = playlistResult.playlist;
        }
        else
        {
            var video = await youtubeService.GetYoutubeVideoInfo(url, ct);
            tracks = [ToTrack(video)];
        }

        var trackIds = await trackRepo.AddRange(tracks, ct);
        var firstItemId = await queueRepo.AppendRange(queue.Id, trackIds, userId, ct);

        var firstItem = await queueRepo.GetItem(firstItemId, ct)
                        ?? throw new InvalidOperationException("Queue item was not created");

        PreloadSource(firstItem.Track.ExternalUrl);

        return new EnqueueResult(firstItem, tracks.Count, isPlaylist, playlist);
    }

    private static TrackDb ToTrack(IVideo video) => new()
    {
        Title = video.Title,
        ExternalUrl = video.Url,
        Artist = video.Author.ChannelTitle,
        ArtistUrl =  video.Author.ChannelUrl,
        Duration = (int?)video.Duration?.TotalSeconds ?? 0,
        ThumbnailUrl = video.Thumbnails.GetWithHighestResolution().Url,
    };

    private void PreloadSource(string trackUrl)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await youtubeService.GetAudioStreamUrl(trackUrl, cts.Token);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Preload failed for {Url}", trackUrl);
            }
        });
    }
}