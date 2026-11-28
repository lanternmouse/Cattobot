using System.Collections.Concurrent;
using Cattobot.Models;
using Cattobot.Services.Abstractions;
using NetCord.Gateway;
using NetCord.Gateway.Voice;
using NetCord.Logging;

namespace Cattobot.Services;

public class VoiceChatService : IVoiceChatService
{
    private readonly GatewayClient _discordClient;
    private readonly IMusicPlayerManager _musicPlayerManager;
    private readonly ConcurrentDictionary<ulong, VoiceChat> _voiceClients = new();
    private readonly ConcurrentDictionary<ulong, SemaphoreSlim> _locks = new();

    public VoiceChatService(GatewayClient discordClient, IMusicPlayerManager musicPlayerManager)
    {
        discordClient.VoiceStateUpdate += HandleVoiceStateUpdate;
        
        _musicPlayerManager = musicPlayerManager;
        _discordClient = discordClient;
    }

    public VoiceClient? GetVoiceClient(ulong guildId)
    {
        return _voiceClients.GetValueOrDefault(guildId)?.VoiceClient;
    }
    
    public ulong? GetVoiceChannelId(ulong guildId)
    {
        return _voiceClients.GetValueOrDefault(guildId)?.ChannelId;
    }

    public async Task<VoiceChat> TryConnect(ulong guildId, ulong channelId)
    {
        var gate = _locks.GetOrAdd(guildId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            if (_voiceClients.TryGetValue(guildId, out var existing) && existing.VoiceClient != null)
            {
                if (existing.ChannelId == channelId) return existing;

                var previous = existing.ChannelId;
                existing.ChannelId = channelId; // set first so the handler ignores it
                try
                {
                    await _discordClient.UpdateVoiceStateAsync(
                        new VoiceStateProperties(guildId, channelId), cancellationToken: cts.Token);
                }
                catch
                {
                    existing.ChannelId = previous;
                    throw;
                }

                return existing;
            }

            var chat = new VoiceChat { ChannelId = channelId, VoiceClient = null };
            _voiceClients[guildId] = chat; // needed so the join's own event isn't treated as stray
            try
            {
                var client =
                    await _discordClient.JoinVoiceChannelAsync(guildId, channelId, 
                        configuration: new VoiceClientConfiguration()
                        {
                            Logger = new ConsoleLogger()
                        },
                        cancellationToken: cts.Token);
                await client.StartAsync(cts.Token);
                await client.EnterSpeakingStateAsync(new SpeakingProperties(SpeakingFlags.Microphone),
                    cancellationToken: cts.Token);
                chat.VoiceClient = client;
                return chat;
            }
            catch
            {
                _voiceClients.TryRemove(guildId, out _);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task Disconnect(ulong guildId)
    {
        await _discordClient.UpdateVoiceStateAsync(new VoiceStateProperties(guildId, null));
        _voiceClients.TryRemove(guildId, out _);
    }

    private async ValueTask HandleVoiceStateUpdate(VoiceState state)
    {
        if (state.UserId != _discordClient.Id) return;

        if (state.ChannelId == null)
        {
            _voiceClients.TryRemove(state.GuildId, out _);
            _musicPlayerManager.Drop(state.GuildId);
        }
        else
        {
            if (!_voiceClients.TryGetValue(state.GuildId, out var voiceClient))
            {
                await Disconnect(state.GuildId);
                return;
            }

            if (voiceClient.ChannelId != state.ChannelId)
            {
                _voiceClients.TryRemove(state.GuildId, out _);

                await TryConnect(state.GuildId, state.ChannelId.Value);
                
                voiceClient.VoiceClient?.Dispose();
            }
        }
    }
}