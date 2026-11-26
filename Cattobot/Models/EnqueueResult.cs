using Cattobot.Db.Models;
using YoutubeExplode.Playlists;

namespace Cattobot.Models;

public record EnqueueResult(TrackQueueItemDb FirstItem, int Count, bool IsPlaylist, Playlist? Playlist);