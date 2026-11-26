using System.Collections.Concurrent;
using Cattobot.Db.Models.Enums;
using Cattobot.Models;
using Cattobot.Services.Abstractions;

namespace Cattobot.Services;

public class MusicPlayerManager(
    IServiceProvider serviceProvider)
    : IMusicPlayerManager
{
    private readonly ConcurrentDictionary<ulong, MusicPlayer> _players = new();

    public MusicPlayer GetOrCreate(ulong guildId)
    {
        if (_players.TryGetValue(guildId, out var player))
            return player;

        player = serviceProvider.GetService(typeof(IMusicPlayer)) as MusicPlayer;

        player!.State = new MusicPlayerContext
        {
            GuildId = guildId,
            Status = MusicPlayerStatus.Stopped
        };

        _players[guildId] = player;

        return player;
    }
    
    public void Drop(ulong guildId)
    {
        if (_players.TryGetValue(guildId, out var player))
        {
            player.Stop();
        }

        _players.Remove(guildId, out _);
    }
}