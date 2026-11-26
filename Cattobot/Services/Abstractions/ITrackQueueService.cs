using Cattobot.Models;

namespace Cattobot.Services.Abstractions;

public interface ITrackQueueService
{
    Task<EnqueueResult> EnqueueFromQuery(ulong guildId, ulong userId, string query, CancellationToken ct = default);
}