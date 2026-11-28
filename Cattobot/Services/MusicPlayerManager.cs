using System.Collections.Concurrent;
using Cattobot.Db.Models.Enums;
using Cattobot.Models;
using Cattobot.Services.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Cattobot.Services;

public class MusicPlayerManager(
    IServiceProvider serviceProvider)
    : IMusicPlayerManager
{
    private readonly ConcurrentDictionary<ulong, MusicPlayer> _players = new();

    public MusicPlayer GetOrCreate(ulong guildId) =>
        _players.GetOrAdd(guildId, id =>
        {
            var player = (MusicPlayer)serviceProvider.GetRequiredService<IMusicPlayer>();
            player.State = new MusicPlayerContext
            {
                GuildId = id,
                Status = MusicPlayerStatus.Stopped
            };
            return player;
        });
    
    public void Drop(ulong guildId)
    {
        if (_players.TryRemove(guildId, out var player))
        {
            player.Stop();
            (player as IDisposable).Dispose();
        }
    }
}