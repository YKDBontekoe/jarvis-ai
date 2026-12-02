using System.Collections.Concurrent;
using System.Diagnostics;
using Jarvis.Agents;
using Jarvis.Agents.Voice;
using Jarvis.Api.Realtime.Engines;
using Jarvis.Application.Settings;
using LiveKit.Proto;
using LiveKit.Rtc;
using Microsoft.AspNetCore.SignalR;

namespace Jarvis.Api.Realtime;

/// <summary>Runs one LiveKit voice room per active voice session, each with the owner's chosen engine.</summary>
public sealed class VoiceRuntime(
    IConfiguration configuration,
    VoiceBackendSession backend,
    VoiceEngineFactory engines,
    VoiceMetricsStore metrics,
    IHubContext<JarvisEventsHub> hub,
    ILogger<VoiceRuntime> logger) : IHostedService
{
    private readonly ConcurrentDictionary<string, VoiceRoomSession> _sessions = new();

    /// <summary>Starts the room and its engine; returns the engine that actually runs (after any fallback).</summary>
    public async Task<string> StartSessionAsync(string room, Guid conversationId, Guid ownerId, string? voice,
        CancellationToken cancellationToken)
    {
        var apiKey = configuration["LiveKit:ApiKey"];
        var apiSecret = configuration["LiveKit:ApiSecret"];
        var internalUrl = configuration["LiveKit:InternalUrl"];
        var workerSecret = configuration["Voice:WorkerSecret"];
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(apiSecret) ||
            string.IsNullOrWhiteSpace(workerSecret) || string.IsNullOrWhiteSpace(internalUrl))
            throw new InvalidOperationException("LiveKit is not configured.");

        // Resolving the engine opens its provider connections now, before the phone has even joined the room.
        var lease = await engines.CreateAsync(ownerId, conversationId, cancellationToken);
        var session = new VoiceRoomSession(room, conversationId, ownerId, voice, LiveKitAccess.ToWebSocketUrl(internalUrl),
            LiveKitAccess.CreateRoomToken(apiKey, apiSecret, room, "jarvis-voice", DateTimeOffset.UtcNow.AddMinutes(30),
                canUpdateOwnMetadata: true), lease, engines.CreateCodex, backend, hub, metrics, logger);
        if (!_sessions.TryAdd(room, session))
        {
            await session.DisposeAsync();
            throw new InvalidOperationException("A voice session is already starting for that LiveKit room.");
        }

        try
        {
            await session.StartUntilReadyAsync(cancellationToken);
        }
        catch
        {
            _sessions.TryRemove(room, out _);
            await session.DisposeAsync();
            throw;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await session.RunAsync();
            }
            finally
            {
                _sessions.TryRemove(room, out _);
                await session.DisposeAsync();
            }
        });
        return session.EngineName;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var session in _sessions.Values)
            await session.DisposeAsync();
        _sessions.Clear();
    }
}

/// <summary>
/// The LiveKit side of a voice session: joins the room, forwards the microphone to the engine, plays the engine's
/// audio, publishes captions and phases, persists both sides of the conversation and measures latency. It knows
/// nothing about any provider; <see cref="IVoiceEngine"/> does.
/// </summary>
internal sealed class VoiceRoomSession(
    string roomName,
    Guid conversationId,
    Guid ownerId,
    string? codexVoice,
    string liveKitUrl,
    string agentToken,
    VoiceEngineLease lease,
    Func<IVoiceEngine> codexFallback,
    VoiceBackendSession backend,
    IHubContext<JarvisEventsHub> hub,
    VoiceMetricsStore metrics,
    ILogger logger) : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly VoicePlaybackGate _playback = new();
    private readonly VoiceBargeIn _barge = new();
    private readonly Room _room = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Task> _audioTasks = [];
    private readonly HashSet<string> _forwardedTracks = [];
    private VoiceEngineLease _lease = lease;
    private AudioSource? _outputSource;
    private OrderedAudioOutput? _audioOut;
    private string _phase = "";
    private string _assistantTranscript = "";
    private int _epoch;
    private double? _lastAudioFrameAt;
    private double? _audioEndsAt;
    private double? _assistantResponseDoneAt;
    private double? _lastOutputFrameSeenAt;
    private double? _holdDetectedAt;
    private double? _consideringAt;
    private VoiceTurnTimeline? _timeline;

    private IVoiceEngine Engine => _lease.Engine;
    public string EngineName => Engine.Name;
    private bool IsCodex => Engine.Name == VoiceEngines.CodexRealtime;

    /// <summary>How long the phone may drop out of the room (network switch, full reconnect) before the session ends.</summary>
    internal static readonly TimeSpan RejoinGrace = TimeSpan.FromSeconds(20);

    /// <summary>A pause in realtime audio this long means the next frame starts a new reply.</summary>
    private const double NewReplyGapSeconds = 0.6;

    public async Task StartUntilReadyAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _room.ConnectAsync(liveKitUrl, agentToken, new LiveKit.Rtc.RoomOptions { AutoSubscribe = true }, linked.Token);
        await SetAttributeAsync("jarvis.voice.status", "starting");
        VoiceSessionSnapshot snapshot;
        try
        {
            snapshot = await backend.GetSessionAsync(ownerId, conversationId, linked.Token);
            if (string.IsNullOrWhiteSpace(snapshot.Instructions))
                snapshot = snapshot with { Instructions = VoiceSpeech.Prompt };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not load Jarvis voice tools and memory context.");
            snapshot = new VoiceSessionSnapshot(VoiceSpeech.Prompt, []);
        }

        try
        {
            await StartEngineAsync(snapshot, linked.Token);
        }
        catch (Exception exception) when (!IsCodex && exception is not OperationCanceledException)
        {
            // A provider outage must not cost the owner their voice mode: fall back to Codex realtime.
            logger.LogWarning(exception, "Voice engine {Engine} could not start; falling back to Codex realtime.",
                Engine.Description);
            await _lease.DisposeAsync();
            _lease = new VoiceEngineLease(codexFallback(), null);
            try
            {
                await StartEngineAsync(snapshot, linked.Token);
            }
            catch
            {
                await SetAttributeAsync("jarvis.voice.status", "unavailable");
                throw;
            }
        }
        catch
        {
            await SetAttributeAsync("jarvis.voice.status", "unavailable");
            throw;
        }

        _outputSource = new AudioSource(VoicePcm.Rate, 1, 20_000);
        var outputTrack = LocalAudioTrack.Create("jarvis-voice", _outputSource);
        await _room.LocalParticipant!.PublishTrackAsync(outputTrack, cancellationToken: linked.Token);
        _audioOut = new OrderedAudioOutput(_outputSource);
        _playback.AllowRealtimeOutput();
        await SetAttributeAsync("jarvis.voice.engine", Engine.Name);
        await SetAttributeAsync("jarvis.voice.status", "ready");
        await SetPhaseAsync("listening");
        _ready.TrySetResult();
    }

    private Task StartEngineAsync(VoiceSessionSnapshot snapshot, CancellationToken cancellationToken) =>
        Engine.StartAsync(new VoiceEngineContext(ownerId, conversationId, snapshot.Instructions, snapshot.Tools,
            IsCodex ? codexVoice : null), cancellationToken);

    public async Task RunAsync()
    {
        var ct = _lifetime.Token;
        Task? playbackPhase = null;
        Task? events = null;
        try
        {
            await _ready.Task.WaitAsync(ct);
            var participant = await WaitForParticipantAsync(ct);
            logger.LogInformation("Voice runtime joined room {Room} for conversation {ConversationId} ({Engine}).",
                roomName, conversationId, Engine.Description);
            events = PumpEngineEventsAsync(ct);
            playbackPhase = MonitorPlaybackPhaseAsync(ct);
            _room.TrackSubscribed += (_, e) => Forward(e.Track, ct);
            var left = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationTokenSource? rejoin = null;
            var rejoinGate = new object();
            _room.ParticipantDisconnected += (_, disconnected) =>
            {
                if (disconnected.Identity != participant.Identity) return;
                // A phone that switches networks can leave and rejoin with the same identity. Keep the engine
                // running for a short while instead of ending the conversation on every full reconnect.
                lock (rejoinGate)
                {
                    rejoin?.Cancel();
                    rejoin = new CancellationTokenSource();
                    var token = rejoin.Token;
                    _ = Task.Delay(RejoinGrace, token).ContinueWith(_ => left.TrySetResult(),
                        CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
                }
                logger.LogInformation("Voice participant left room {Room}; waiting {Seconds}s for a rejoin.",
                    roomName, RejoinGrace.TotalSeconds);
            };
            _room.ParticipantConnected += (_, joined) =>
            {
                if (joined.Identity != participant.Identity) return;
                lock (rejoinGate)
                {
                    rejoin?.Cancel();
                    rejoin = null;
                }
            };
            _room.Disconnected += (_, _) => left.TrySetResult();
            foreach (var publication in participant.TrackPublications.Values)
                if (publication.Track is { } track)
                    Forward(track, ct);

            var finished = await Task.WhenAny(Engine.Completion, left.Task);
            if (finished == Engine.Completion && !ct.IsCancellationRequested)
            {
                logger.LogError("Voice engine {Engine} stopped while the voice session was still live.",
                    Engine.Description);
                await SetAttributeAsync("jarvis.voice.status", "unavailable");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Voice session for conversation {ConversationId} failed.", conversationId);
        }
        finally
        {
            await _lifetime.CancelAsync();
            foreach (var task in new[] { playbackPhase, events })
                if (task is not null)
                    try { await task; } catch (OperationCanceledException) { }
        }
    }

    private async Task<Participant> WaitForParticipantAsync(CancellationToken cancellationToken)
    {
        if (_room.RemoteParticipants.Count > 0)
            return _room.RemoteParticipants.Values.First();
        var arrived = new TaskCompletionSource<Participant>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnConnected(object? _, Participant participant) => arrived.TrySetResult(participant);
        _room.ParticipantConnected += OnConnected;
        try
        {
            if (_room.RemoteParticipants.Count > 0)
                return _room.RemoteParticipants.Values.First();
            return await arrived.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
        }
        finally
        {
            _room.ParticipantConnected -= OnConnected;
        }
    }

    private void Forward(Track track, CancellationToken cancellationToken)
    {
        if (track.Kind != TrackKind.KindAudio) return;
        // The subscribed event and the initial publication scan can both see the same track; forwarding it twice
        // doubles every microphone sample and garbles what the engine hears.
        lock (_forwardedTracks)
        {
            if (!_forwardedTracks.Add(track.Sid)) return;
            _audioTasks.Add(ForwardAudioAsync(track, cancellationToken));
        }
    }

    private async Task ForwardAudioAsync(Track track, CancellationToken cancellationToken)
    {
        try
        {
            using var stream = new AudioStream(track, VoicePcm.Rate, 1, 20);
            await foreach (var evt in stream.WithCancellation(cancellationToken))
                Engine.PushMicrophone(VoicePcm.ToInt16(evt.Frame.DataBytes), Now());
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not forward LiveKit microphone audio to the voice engine.");
        }
    }

    private async Task PumpEngineEventsAsync(CancellationToken cancellationToken)
    {
        await foreach (var evt in Engine.Events.ReadAllAsync(cancellationToken))
        {
            try
            {
                await HandleAsync(evt, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Could not handle a voice engine event.");
            }
        }
    }

    internal async Task HandleAsync(VoiceEngineEvent evt, CancellationToken cancellationToken)
    {
        var now = Now();
        switch (evt)
        {
            case VoiceEngineEvent.UserTranscript { Final: false } partial:
                await PublishCaptionAsync("user", partial.Text, false, cancellationToken);
                // Codex speaks through its own realtime model; its barge-in is judged here from live transcripts.
                if (IsCodex && _barge.Consider(partial.Text, _assistantTranscript, _phase == "speaking", now))
                {
                    Duck(true);
                    await SetPhaseAsync("listening");
                }
                break;
            case VoiceEngineEvent.UserTranscript final:
                await PublishCaptionAsync("user", final.Text, true, cancellationToken);
                if (_phase == "speaking" && VoiceSpeech.IsEcho(final.Text, _assistantTranscript)) return;
                _ = PersistAsync("user", final.Text);
                _assistantTranscript = "";
                _assistantResponseDoneAt = null;
                _lastAudioFrameAt = null;
                _audioEndsAt = null;
                _barge.Reset();
                // A new user turn: let the next reply be heard again after an earlier barge-in muted playback.
                _playback.ResumeForNewReply();
                await SetPhaseAsync("thinking");
                break;
            case VoiceEngineEvent.Considering { Active: true } considering:
                _consideringAt = now;
                await SetPhaseAsync("thinking");
                break;
            case VoiceEngineEvent.Considering:
                _consideringAt = null;
                await SetPhaseAsync("listening");
                break;
            case VoiceEngineEvent.TurnStarted turn:
                _epoch = Math.Max(_epoch, turn.Epoch);
                _audioOut?.DropBefore(turn.Epoch);
                _playback.BeginTurn();
                _playback.AllowRealtimeOutput();
                _timeline = turn.Timeline;
                await SetPhaseAsync("thinking");
                if (_timeline is not null) _timeline.FirstFeedbackAt ??= _consideringAt ?? Now();
                _consideringAt = null;
                break;
            case VoiceEngineEvent.AssistantTranscript { Final: false } delta:
                _assistantTranscript = delta.Text;
                await PublishCaptionAsync("assistant", delta.Text, false, cancellationToken);
                if (IsCodex) await SetPhaseAsync("speaking");
                break;
            case VoiceEngineEvent.AssistantTranscript done:
                _assistantTranscript = done.Text;
                await PublishCaptionAsync("assistant", done.Text, true, cancellationToken);
                _ = PersistAsync("assistant", done.WasInterrupted ? done.Text + " —" : done.Text);
                break;
            case VoiceEngineEvent.ResponseDone:
                _assistantResponseDoneAt = now;
                if (_timeline is not null) FinishTimeline();
                break;
            case VoiceEngineEvent.AssistantAudio audio:
                await PlayAsync(audio.Pcm, audio.Epoch, now);
                break;
            case VoiceEngineEvent.Backchannel clip:
                // Acknowledgments never talk over Jarvis' own reply.
                if (_audioEndsAt is { } ends && ends > now) break;
                _audioOut?.Enqueue(Frame(clip.Pcm), _epoch);
                if (_timeline is not null) _timeline.FirstFeedbackAt ??= now;
                break;
            case VoiceEngineEvent.PlaybackHold hold:
                _audioOut?.Pause();
                _holdDetectedAt = hold.DetectedAt;
                RecordInterruption(Now() - hold.DetectedAt);
                await SetPhaseAsync("listening");
                break;
            case VoiceEngineEvent.PlaybackResume:
                _holdDetectedAt = null;
                _audioOut?.Resume();
                await SetPhaseAsync("speaking");
                break;
            case VoiceEngineEvent.Interrupted interrupted:
                _epoch = Math.Max(_epoch, interrupted.NewEpoch);
                Duck(true);
                _audioOut?.DropBefore(interrupted.NewEpoch);
                // A hold already stopped the audio and recorded the latency.
                if (_holdDetectedAt is null) RecordInterruption(Now() - interrupted.DetectedAt);
                _holdDetectedAt = null;
                _audioEndsAt = null;
                await SetPhaseAsync("listening");
                break;
            case VoiceEngineEvent.Failed failure:
                logger.LogWarning("Voice engine reported: {Message}", failure.Message);
                if (failure.Fatal) break;
                Duck(true);
                _assistantResponseDoneAt = null;
                await SpeakErrorAsync(failure.Message, cancellationToken);
                break;
        }
    }

    private async Task PlayAsync(short[] pcm, int? epoch, double now)
    {
        if (epoch is { } frameEpoch && frameEpoch < _epoch) return;
        if (epoch is null)
        {
            // Codex has no turn epochs: a gap in its audio starts a new reply.
            if (_lastOutputFrameSeenAt is { } previous && now - previous >= NewReplyGapSeconds)
                _playback.ResumeForNewReply();
            _lastOutputFrameSeenAt = now;
        }
        var generation = _playback.AcceptFrame();
        if (generation is null || generation != _playback.Generation) return;
        if (_audioEndsAt is null || _audioEndsAt < now) _audioEndsAt = now;
        _audioEndsAt += pcm.Length / (double)VoicePcm.Rate;
        _lastAudioFrameAt = now;
        await SetPhaseAsync("speaking");
        _audioOut?.Enqueue(Frame(pcm), epoch ?? _epoch);
        if (_timeline is not null && _timeline.FirstAudioPublishedAt is null)
        {
            _timeline.FirstAudioPublishedAt = now;
            _timeline.FirstFeedbackAt ??= now;
            FinishTimeline();
        }
    }

    private void FinishTimeline()
    {
        if (_timeline is not { } timeline) return;
        _timeline = null;
        Publish(timeline.ToMetrics());
    }

    private void RecordInterruption(double seconds) =>
        Publish(new VoiceTurnMetrics(Engine.Name, false, null, null, null, null, null, null,
            Math.Round(Math.Max(0, seconds) * 1000, 1)));

    private void Publish(VoiceTurnMetrics turn)
    {
        metrics.Record(ownerId, turn);
        _ = hub.Clients.Group(JarvisEventsHub.GroupName(conversationId))
            .SendAsync("voice.metrics", new { conversationId, metrics = turn });
    }

    private static AudioFrame Frame(short[] pcm) =>
        new(VoicePcm.ToBytes(pcm), VoicePcm.Rate, 1, pcm.Length);

    private async Task SpeakErrorAsync(string message, CancellationToken cancellationToken)
    {
        try
        {
            _playback.BeginTurn();
            _playback.AllowRealtimeOutput();
            await SetPhaseAsync("speaking");
            await Engine.SpeakNoticeAsync(IsCodex ? "I could not complete that. Check the Jarvis app." : message,
                cancellationToken);
            if (!IsCodex) await PublishCaptionAsync("assistant", message, true, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not speak the voice error.");
        }
    }

    private async Task MonitorPlaybackPhaseAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(100, cancellationToken);
                var now = Now();
                if (_phase == "speaking" && _lastAudioFrameAt is { } last && _audioEndsAt is { } ends &&
                    now >= ends + 0.12 && now - last >= 0.25)
                    await SetPhaseAsync("listening");
                else if (_phase == "speaking" && _assistantResponseDoneAt is { } done && _lastAudioFrameAt is null &&
                         now - done >= 1)
                    await SetPhaseAsync("listening");
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Duck(bool suppressInflight)
    {
        _playback.Duck(suppressInflight);
        _audioOut?.Clear();
        _barge.Reset();
    }

    private Task PersistAsync(string role, string text) =>
        backend.PersistUtteranceAsync(ownerId, conversationId, role, text, CancellationToken.None);

    private async Task PublishCaptionAsync(string role, string text, bool final, CancellationToken cancellationToken)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        if (text.Length > 2_000) text = text[..2_000];
        try
        {
            await hub.Clients.Group(JarvisEventsHub.GroupName(conversationId))
                .SendAsync("voice.caption", new { conversationId, role, text, final }, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogDebug(exception, "Could not publish a voice caption.");
        }
    }

    private async Task SetPhaseAsync(string value)
    {
        if (_phase == value) return;
        _phase = value;
        await SetAttributeAsync("jarvis.voice.phase", value);
    }

    private async Task SetAttributeAsync(string key, string value)
    {
        try
        {
            if (_room.LocalParticipant is { } local)
                await local.SetAttributesAsync(new Dictionary<string, string> { [key] = value });
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "Could not publish voice attribute {Key}.", key);
        }
    }

    private int _disposed;

    private static double Now() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        Duck(false);
        await _lifetime.CancelAsync();
        Task[] audioTasks;
        lock (_forwardedTracks) audioTasks = [.. _audioTasks];
        foreach (var task in audioTasks)
            try { await task.WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* cancelled */ }
        if (_audioOut is not null) await _audioOut.DisposeAsync();
        await _lease.DisposeAsync();
        _outputSource?.Dispose();
        try { await _room.DisconnectAsync(); } catch { /* already gone */ }
        _room.Dispose();
        _lifetime.Dispose();
    }
}

/// <summary>The sink <see cref="OrderedAudioOutput"/> plays into (LiveKit's <see cref="AudioSource"/> in production).</summary>
internal interface IAudioSink
{
    Task CaptureAsync(AudioFrame frame);
    void ClearQueue();
}

/// <summary>
/// Plays reply audio in order while keeping only about <see cref="LeadSeconds"/> queued in LiveKit, so a barge-in
/// silences Jarvis within one frame instead of after seconds of already-buffered speech. Frames carry the epoch of
/// the reply they belong to; <see cref="DropBefore"/> discards everything from interrupted replies, and
/// <see cref="Pause"/>/<see cref="Resume"/> hold playback without losing what the LiveKit buffer still held.
/// </summary>
internal sealed class OrderedAudioOutput : IAsyncDisposable
{
    public const double LeadSeconds = 0.12;

    private readonly IAudioSink _sink;
    private readonly LinkedList<(AudioFrame Frame, int Epoch)> _queue = new();
    private readonly List<(AudioFrame Frame, int Epoch, double EndsAt)> _inFlight = [];
    private readonly SemaphoreSlim _signal = new(0);
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _play;
    private readonly Func<double> _clock;
    private double _queuedUntil;
    private int _minimumEpoch;
    private bool _paused;

    public OrderedAudioOutput(AudioSource source) : this(new LiveKitSink(source)) { }

    internal OrderedAudioOutput(IAudioSink sink, Func<double>? clock = null)
    {
        _sink = sink;
        _clock = clock ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        _play = PlayAsync();
    }

    public int Queued
    {
        get { lock (_gate) return _queue.Count; }
    }

    public void Enqueue(AudioFrame frame, int epoch = 0)
    {
        lock (_gate)
        {
            if (epoch < _minimumEpoch) return;
            _queue.AddLast((frame, epoch));
        }
        _signal.Release();
    }

    /// <summary>Drops every queued or buffered frame now.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _queue.Clear();
            _inFlight.Clear();
            _queuedUntil = 0;
        }
        _sink.ClearQueue();
    }

    /// <summary>Discards frames of older replies and never plays them again.</summary>
    public void DropBefore(int epoch)
    {
        var cleared = false;
        lock (_gate)
        {
            if (epoch <= _minimumEpoch) return;
            _minimumEpoch = epoch;
            for (var node = _queue.First; node is not null;)
            {
                var next = node.Next;
                if (node.Value.Epoch < epoch) _queue.Remove(node);
                node = next;
            }
            if (_inFlight.Any(item => item.Epoch < epoch))
            {
                _inFlight.Clear();
                _queuedUntil = 0;
                cleared = true;
            }
        }
        if (cleared) _sink.ClearQueue();
    }

    /// <summary>Stops sound immediately; frames LiveKit had not played yet go back to the front of the queue.</summary>
    public void Pause()
    {
        lock (_gate)
        {
            if (_paused) return;
            _paused = true;
            var now = _clock();
            for (var i = _inFlight.Count - 1; i >= 0; i--)
                if (_inFlight[i].EndsAt > now)
                    _queue.AddFirst((_inFlight[i].Frame, _inFlight[i].Epoch));
            _inFlight.Clear();
            _queuedUntil = 0;
        }
        _sink.ClearQueue();
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (!_paused) return;
            _paused = false;
        }
        _signal.Release();
    }

    private async Task PlayAsync()
    {
        var token = _stop.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await _signal.WaitAsync(token);
                while (true)
                {
                    AudioFrame frame;
                    int epoch;
                    double wait;
                    lock (_gate)
                    {
                        if (_paused || _queue.First is null) break;
                        var now = _clock();
                        wait = _queuedUntil - now - LeadSeconds;
                        (frame, epoch) = _queue.First.Value;
                        if (wait <= 0)
                        {
                            _queue.RemoveFirst();
                            var duration = frame.SamplesPerChannel / (double)frame.SampleRate;
                            _queuedUntil = Math.Max(_queuedUntil, now) + duration;
                            _inFlight.RemoveAll(item => item.EndsAt < now);
                            _inFlight.Add((frame, epoch, _queuedUntil));
                        }
                    }
                    if (wait > 0)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(Math.Min(wait, 0.05)), token);
                        continue;
                    }
                    try { await _sink.CaptureAsync(frame); }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        // A dropped frame is preferable to tearing down playback.
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        Clear();
        await _stop.CancelAsync();
        try { await _play.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch { /* abandoned */ }
        _stop.Dispose();
    }

    private sealed class LiveKitSink(AudioSource source) : IAudioSink
    {
        public Task CaptureAsync(AudioFrame frame) => source.CaptureFrameAsync(frame);
        public void ClearQueue() => source.ClearQueue();
    }
}
