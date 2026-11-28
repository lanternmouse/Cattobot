using NetCord.Gateway.Voice;

namespace Cattobot.Models;

public class VoiceChat
{
    public ulong ChannelId { get; set; }
    public VoiceClient? VoiceClient { get; set; }
}