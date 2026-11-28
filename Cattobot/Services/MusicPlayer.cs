using Cattobot.Db.Models;
using Cattobot.Db.Models.Enums;
using Cattobot.Extensions;
using Cattobot.Helpers;
using Cattobot.Models;
using Cattobot.Services.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetCord;
using NetCord.Gateway.Voice;
using NetCord.Rest;

namespace Cattobot.Services;

public class MusicPlayer(
    IYoutubeService youtubeService,
    ILogger<MusicPlayer> logger,
    IServiceScopeFactory serviceScopeFactory,
    IVoiceChatService voiceChatService)
    : IMusicPlayer, IDisposable
{
    private const int MaxConsecutiveFailures = 3;
    private const int MaxReplaysPerTrack = 2;
    private static readonly TimeSpan VoiceClientWaitTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private readonly Lock _processLock = new();

    private CancellationTokenSource? _loopCts;
    private CancellationTokenSource? _trackCts;
    private Task _loopTask = Task.CompletedTask;
    private bool _restartRequested;
    private bool _disposed;

    public MusicPlayerContext State { get; set; } = new();
    
    public void StartQueueIfStopped(Guid? initialTrackItemId, CancellationToken ct = default)
    {
        if (voiceChatService.GetVoiceClient(State.GuildId) == null) return;

        lock (_gate)
        {
            if (_disposed || State.Status != MusicPlayerStatus.Stopped) return;

            State.Status = MusicPlayerStatus.Playing;
            State.IsSkipped = false;
            _restartRequested = false;

            var loopCts = new CancellationTokenSource();
            _loopCts = loopCts;
            
            var previous = _loopTask;
            _loopTask = Task.Run(() => RunQueueSafe(initialTrackItemId, previous, loopCts), CancellationToken.None);
        }
    }

    public void Stop() => _ = RequestStop();

    public async Task StopAsync()
    {
        var loop = RequestStop();
        try
        {
            await loop.WaitAsync(StopTimeout);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Queue loop for guild {GuildId} did not stop in time", State.GuildId);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        Stop();
    }
    
    public void NotifyVoiceClientChanged()
    {
        CancellationTokenSource? trackCts;
        lock (_gate)
        {
            trackCts = _trackCts;
            if (trackCts != null) _restartRequested = true;
        }

        Cancel(trackCts);
    }

    private Task RequestStop()
    {
        CancellationTokenSource? loopCts;
        CancellationTokenSource? trackCts;
        Task loop;

        lock (_gate)
        {
            State.Status = MusicPlayerStatus.Stopped;
            loopCts = _loopCts;
            trackCts = _trackCts;
            loop = _loopTask;
        }

        Cancel(loopCts);
        Cancel(trackCts);
        CloseEncodingProcess();

        return loop;
    }

    private static void Cancel(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }
    
    public void SetTextChannel(TextChannel textChannel) => State.TextChannel = textChannel;

    public void SetCommandInteractionToFollowup(ApplicationCommandInteraction interaction) =>
        State.CommandInteractionToReply = interaction;

    public void SetButtonInteractionToFollowup(ButtonInteraction interaction) =>
        State.ButtonInteractionToReply = interaction;
    
    private async Task RunQueueSafe(Guid? initialTrackItemId, Task previousLoop, CancellationTokenSource loopCts)
    {
        try
        {
            try
            {
                await previousLoop;
            }
            catch
            {
                // ignore
            }

            await RunQueue(initialTrackItemId, loopCts);
        }
        catch (OperationCanceledException)
        {
            // normal stop
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Queue loop crashed for guild {GuildId}", State.GuildId);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_loopCts, loopCts))
                {
                    State.Status = MusicPlayerStatus.Stopped;
                    _loopCts = null;
                }
            }

            loopCts.Dispose();
        }
    }

    private async Task RunQueue(Guid? initialTrackItemId, CancellationTokenSource loopCts)
    {
        var ct = loopCts.Token;
        ct.ThrowIfCancellationRequested();

        var queue = await WithRepo(x => x.GetOrCreate(State.GuildId, ct));

        try
        {
            if (initialTrackItemId != null)
                await WithRepo(x => x.SetCurrentItem(queue.Id, initialTrackItemId.Value, ct));

            var currentItem = await WithRepo(x => x.GetCurrentItem(queue.Id, ct));

            if (currentItem == null)
            {
                currentItem = await WithRepo(x => x.GetFirstItem(queue.Id, ct));
                await WithRepo(x => x.SetCurrentItem(queue.Id, currentItem?.Id, ct));
            }

            var failures = 0;
            var replays = 0;

            while (currentItem != null)
            {
                ct.ThrowIfCancellationRequested();

                using var trackCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

                var skippedBeforeStart = false;
                lock (_gate)
                {
                    if (State.IsSkipped)
                    {
                        State.IsSkipped = false;
                        skippedBeforeStart = true;
                    }
                    else
                    {
                        _restartRequested = false;
                        _trackCts = trackCts;
                        if (State.Status == MusicPlayerStatus.Paused) State.Status = MusicPlayerStatus.Playing;
                    }
                }

                if (skippedBeforeStart)
                {
                    currentItem = await WithRepo(x => x.GetCurrentItem(queue.Id, ct));
                    continue;
                }

                var played = currentItem;
                var voiceLost = false;
                var replay = false;

                try
                {
                    var voiceClient = await WaitForVoiceClientAsync(ct);

                    if (voiceClient == null)
                    {
                        voiceLost = true;
                    }
                    else
                    {
                        if (!trackCts.IsCancellationRequested)
                            await SendPlayingNowMessage(played);

                        try
                        {
                            await PlayOnClientAsync(voiceClient, played, trackCts.Token);
                            failures = 0;
                            replays = 0;
                        }
                        catch (OperationCanceledException) when (trackCts.IsCancellationRequested)
                        {
                            // ignore
                        }
                        catch (Exception ex)
                        {
                            if (!ReferenceEquals(voiceChatService.GetVoiceClient(State.GuildId), voiceClient))
                            {
                                logger.LogWarning(ex, "Voice client replaced during playback in guild {GuildId}",
                                    State.GuildId);
                                replay = true;
                            }
                            else
                            {
                                failures++;
                                logger.LogError(ex, "Track playback failed in guild {GuildId}", State.GuildId);
                                await SendErrorMessage(played, ex.Message);
                            }
                        }
                    }
                }
                finally
                {
                    lock (_gate) { _trackCts = null; }
                }

                if (voiceLost)
                {
                    logger.LogWarning("No voice client for guild {GuildId}, stopping queue", State.GuildId);
                    break;
                }

                bool skipped, restarted;
                lock (_gate)
                {
                    skipped = State.IsSkipped;
                    State.IsSkipped = false;
                    restarted = _restartRequested;
                    _restartRequested = false;
                }

                ct.ThrowIfCancellationRequested();

                if (failures >= MaxConsecutiveFailures)
                {
                    logger.LogWarning("Too many consecutive failures in guild {GuildId}, stopping queue",
                        State.GuildId);
                    break;
                }

                var latest = await WithRepo(x => x.GetCurrentItem(queue.Id, ct));

                // Advance only if nobody else moved the queue pointer while this track was playing.
                if (!skipped && latest != null && latest.Id == played.Id)
                {
                    if (restarted || replay)
                    {
                        if (replay && ++replays > MaxReplaysPerTrack) break;
                    }
                    else
                    {
                        await WithRepo(x => x.SetCurrentItem(queue.Id, latest.NextItemId, ct));
                        latest = await WithRepo(x => x.GetCurrentItem(queue.Id, ct));
                    }
                }

                currentItem = latest;
            }
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_loopCts, loopCts)) State.Status = MusicPlayerStatus.Stopped;
            }

            try { await WithRepo(x => x.SetCurrentItem(queue.Id, null, CancellationToken.None)); }
            catch (Exception ex) { logger.LogError(ex, "Failed to reset queue in guild {GuildId}", State.GuildId); }

            await DeletePlayingNowMessage();
        }
    }

    private async Task<VoiceClient?> WaitForVoiceClientAsync(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + VoiceClientWaitTimeout;

        while (true)
        {
            var client = voiceChatService.GetVoiceClient(State.GuildId);
            if (client != null) return client;
            if (DateTime.UtcNow >= deadline) return null;

            await Task.Delay(250, ct);
        }
    }
    
    private async Task PlayOnClientAsync(VoiceClient voiceClient, TrackQueueItemDb trackItem, CancellationToken ct)
    {
        var sourceUrl = await youtubeService.GetAudioStreamUrl(trackItem.Track.ExternalUrl, ct);
        ct.ThrowIfCancellationRequested();

        await voiceClient.EnterSpeakingStateAsync(new SpeakingProperties(SpeakingFlags.Microphone),
            cancellationToken: ct);
        await using var voiceStream = voiceClient.CreateVoiceStream();
        await using var opusStream = new OpusEncodeStream(voiceStream, PcmFormat.Short, VoiceChannels.Stereo,
            OpusApplication.Audio);

        CloseEncodingProcess();
        var process = FFmpegProvider.StartEncodeProcess(sourceUrl);
        lock (_processLock) { State.EncodingProcess = process; }

        await using var registration = ct.Register(CloseEncodingProcess);

        try
        {
            await process.StandardOutput.BaseStream.CopyToAsync(opusStream, ct);
            await opusStream.FlushAsync(ct);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        finally
        {
            CloseEncodingProcess();
        }
    }

    private void CloseEncodingProcess()
    {
        var process = State.EncodingProcess;
        if (process == null) return;

        lock (_processLock)
        {
            if (!ReferenceEquals(State.EncodingProcess, process)) return;
            State.EncodingProcess = null;
        }

        try
        {
            process.SendSignalContinue();
            process.SendSignalClose();
        }
        catch
        {
            // ignore
        }

        try { process.Dispose(); }
        catch
        {
            // ignore
        }
    }

    public async Task SkipTo(Guid? itemId, CancellationToken ct = default)
    {
        await WithRepo(async x =>
        {
            var queue = await x.GetOrCreate(State.GuildId, ct);
            await x.SetCurrentItem(queue.Id, itemId, ct);
        });

        CancellationTokenSource? trackCts;
        lock (_gate)
        {
            if (State.Status == MusicPlayerStatus.Stopped) return;

            State.IsSkipped = true;
            trackCts = _trackCts;
        }

        Cancel(trackCts);
    }

    public Task SkipForward(CancellationToken ct = default) =>
        SkipRelative(item => item?.NextItemId, ct);

    public Task SkipBackward(CancellationToken ct = default) =>
        SkipRelative(item => item?.PrevItemId, ct);

    private async Task SkipRelative(Func<TrackQueueItemDb?, Guid?> selector, CancellationToken ct)
    {
        var (hasCurrent, targetId) = await WithRepo(async x =>
        {
            var queue = await x.GetOrCreate(State.GuildId, ct);
            if (queue.CurrentTrackId == null) return (false, null);

            var item = await x.GetCurrentItem(queue.Id, ct);
            return (true, selector(item));
        });

        if (!hasCurrent) return;

        await SkipTo(targetId, ct);
    }

    public async Task Resume(CancellationToken ct = default)
    {
        var item = await GetCurrentItemIfAny(ct);
        if (item == null) return;

        lock (_gate)
        {
            if (State.Status == MusicPlayerStatus.Stopped) return;

            try { State.EncodingProcess?.SendSignalContinue(); }
            catch (Exception ex) { logger.LogWarning(ex, "Failed to resume ffmpeg process"); }

            if (State.Status == MusicPlayerStatus.Paused) State.Status = MusicPlayerStatus.Playing;
        }

        await SendPlayingNowMessage(item);
    }

    public async Task Pause(CancellationToken ct = default)
    {
        var item = await GetCurrentItemIfAny(ct);
        if (item == null) return;

        lock (_gate)
        {
            if (State.Status == MusicPlayerStatus.Stopped) return;

            try { State.EncodingProcess?.SendSignalStop(); }
            catch (Exception ex) { logger.LogWarning(ex, "Failed to pause ffmpeg process"); }

            if (State.Status == MusicPlayerStatus.Playing) State.Status = MusicPlayerStatus.Paused;
        }

        await SendPlayingNowMessage(item);
    }

    private Task<TrackQueueItemDb?> GetCurrentItemIfAny(CancellationToken ct) =>
        WithRepo<TrackQueueItemDb?>(async x =>
        {
            var queue = await x.GetOrCreate(State.GuildId, ct);
            if (queue.CurrentTrackId == null) return null;
            return await x.GetCurrentItem(queue.Id, ct);
        });
    
    private async Task SendPlayingNowMessage(TrackQueueItemDb trackItem)
    {
        try
        {
            var content = State.Status == MusicPlayerStatus.Paused
                ? $":notes: **НА ПАУЗЕ** ~~Сейчас играет {trackItem.Track.Title}~~"
                : $":notes: Сейчас играет **{trackItem.Track.Title}**";

            State.PlayingNowMessage = await SendMessage(new MessageProperties()
                    .WithContent(content)
                    .WithEmbeds([EmbedPropertiesProvider.GetTrackItemEmbed(trackItem)])
                    .WithComponents([ComponentsPropertiesProvider.MusicPlayerComponents(State.Status)]),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in SendPlayingNowMessage");
        }
    }

    private async Task SendErrorMessage(TrackQueueItemDb trackItem, string errorMessage)
    {
        try
        {
            await SendMessage(new MessageProperties()
                    .WithContent($"Ошибка воспроизведения трека " +
                                 $"**{TrackHelper.BuildTitleWithMarkdownUrl(trackItem.Track)}**" +
                                 $"\n{errorMessage}"),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in SendErrorMessage");
        }
    }

    private async Task DeletePlayingNowMessage()
    {
        var message = State.PlayingNowMessage;
        State.PlayingNowMessage = null;
        if (message == null) return;

        try
        {
            await message.DeleteAsync();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not delete playing-now message");
        }
    }

    private async Task<RestMessage?> SendMessage(MessageProperties messageProperties, CancellationToken ct)
    {
        var commandInteraction = State.CommandInteractionToReply;
        if (commandInteraction != null)
        {
            State.CommandInteractionToReply = null;

            await DeletePlayingNowMessage();
            return await commandInteraction.SendFollowupMessageAsync(new InteractionMessageProperties()
                .WithContent(messageProperties.Content)
                .WithEmbeds(messageProperties.Embeds)
                .AddComponents(messageProperties.Components ?? []), cancellationToken: ct);
        }

        var buttonInteraction = State.ButtonInteractionToReply;
        if (buttonInteraction != null)
        {
            State.ButtonInteractionToReply = null;

            try
            {
                await buttonInteraction.SendResponseAsync(InteractionCallback.DeferredModifyMessage,
                    cancellationToken: ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to acknowledge button interaction");
            }

            var existing = State.PlayingNowMessage;
            if (existing != null)
            {
                return await existing.ModifyAsync(a =>
                    a.WithContent(messageProperties.Content)
                        .WithEmbeds(messageProperties.Embeds)
                        .AddComponents(messageProperties.Components ?? []), cancellationToken: ct);
            }

            if (State.TextChannel != null)
                return await State.TextChannel.SendMessageAsync(messageProperties, cancellationToken: ct);

            return null;
        }

        if (State.TextChannel != null)
        {
            await DeletePlayingNowMessage();
            return await State.TextChannel.SendMessageAsync(messageProperties, cancellationToken: ct);
        }

        return null;
    }

    private async Task<T> WithRepo<T>(Func<ITrackQueueRepository, Task<T>> action)
    {
        using var scope = serviceScopeFactory.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<ITrackQueueRepository>());
    }

    private async Task WithRepo(Func<ITrackQueueRepository, Task> action)
    {
        using var scope = serviceScopeFactory.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<ITrackQueueRepository>());
    }
}