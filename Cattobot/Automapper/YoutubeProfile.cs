using Cattobot.Db.Models;
using Cattobot.Models;
using Mapster;
using YoutubeExplode.Videos;

namespace Cattobot.Automapper;

public class YoutubeProfile : IRegister
{
    public void Register(TypeAdapterConfig config)
    {
        config.NewConfig<YoutubeVideoInfo.Root, TrackDb>()
            .Map(d => d.Id, s => Guid.Empty)
            .Map(d => d.Title, s => s.VideoDetails.Title)
            .Map(d => d.Artist, s => s.VideoDetails.Author)
            .Map(d => d.ArtistUrl, s => "https://www.youtube.com/channel/" + s.VideoDetails.ChannelId)
            .Map(d => d.Duration, s => int.Parse(s.VideoDetails.LengthSeconds))
            .Map(d => d.ExternalUrl, s => "https://www.youtube.com/watch?v=" + s.VideoDetails.VideoId)
            .Map(d => d.ThumbnailUrl, s => s.VideoDetails.Thumbnail.Thumbnails.Last().Url);

        config.NewConfig<Video, TrackDb>()
            .Map(d => d.Id, s => Guid.Empty)
            .Map(d => d.Title, s => s.Title)
            .Map(d => d.Artist, s => s.Author.ChannelTitle)
            .Map(d => d.ArtistUrl, s => s.Author.ChannelUrl)
            .Map(d => d.Duration, s => (s.Duration ?? TimeSpan.Zero).TotalSeconds)
            .Map(d => d.ExternalUrl, s => s.Url)
            .Map(d => d.ThumbnailUrl, s => s.Thumbnails.Last().Url);
    }
}