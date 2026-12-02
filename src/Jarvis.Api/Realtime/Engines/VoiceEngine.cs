using System.Threading.Channels;
using Jarvis.Agents;
using Jarvis.Agents.Voice;

namespace Jarvis.Api.Realtime.Engines;

/// <summary>Everything an engine needs to start a session for one conversation.</summary>
public sealed record VoiceEngineContext(
    Guid OwnerId,
    Guid ConversationId,
    string Instructions,
    IReadOnlyList<VoiceToolDescriptor> Tools,
    string? Voice);

/// <summary>What an engine reports to the room. All audio is 24 kHz mono 16-bit PCM.</summary>
public abstract record VoiceEngineEvent
{
    /// <summary>The user's words so far (partial) or a committed user turn (final).</summary>
    public sealed record UserTranscript(string Text, bool Final) : VoiceEngineEvent;

    /// <summary>Jarvis' reply text so far (cumulative) or the finished reply.</summary>
    public sealed record AssistantTranscript(string Text, bool Final, bool WasInterrupted = false) : VoiceEngineEvent;

    /// <summary>Reply audio. Frames of an epoch older than the current one are never played.</summary>
    public sealed record AssistantAudio(short[] Pcm, int? Epoch) : VoiceEngineEvent;

    /// <summary>
    /// The user just went quiet after what reads as a finished request: show at once that Jarvis heard it.
    /// <see cref="Active"/> false withdraws the cue when the user keeps talking.
    /// </summary>
    public sealed record Considering(bool Active, double At) : VoiceEngineEvent;

    /// <summary>The user's turn is over and Jarvis is answering: a new epoch begins.</summary>
    public sealed record TurnStarted(int Epoch, VoiceTurnTimeline? Timeline) : VoiceEngineEvent;

    /// <summary>The reply finished being generated (audio may still be playing).</summary>
    public sealed record ResponseDone(int? Epoch) : VoiceEngineEvent;

    /// <summary>Possible barge-in: stop playback now but keep the audio in case it was a false alarm.</summary>
    public sealed record PlaybackHold(double DetectedAt) : VoiceEngineEvent;

    /// <summary>The possible barge-in was a cough or a noise: continue playback.</summary>
    public sealed record PlaybackResume : VoiceEngineEvent;

    /// <summary>The user interrupted: drop every queued frame of the current reply.</summary>
    public sealed record Interrupted(int NewEpoch, double DetectedAt) : VoiceEngineEvent;

    /// <summary>A short acknowledgment clip, played only while Jarvis is otherwise silent.</summary>
    public sealed record Backchannel(short[] Pcm) : VoiceEngineEvent;

    public sealed record Failed(string Message, bool Fatal) : VoiceEngineEvent;
}

/// <summary>
/// One voice conversation engine: microphone audio in, transcripts and reply audio out. The room
/// (<see cref="VoiceRoomSession"/>) owns LiveKit, playback, captions and persistence for every engine alike.
/// </summary>
public interface IVoiceEngine : IAsyncDisposable
{
    /// <summary>One of <see cref="Jarvis.Application.Settings.VoiceEngines"/>.</summary>
    string Name { get; }

    /// <summary>The provider and model, for diagnostics and metrics.</summary>
    string Description { get; }

    Task StartAsync(VoiceEngineContext context, CancellationToken cancellationToken);

    /// <summary>Called on the audio thread for every 20 ms microphone frame; must never block.</summary>
    void PushMicrophone(ReadOnlySpan<short> pcm24, double capturedAt);

    ChannelReader<VoiceEngineEvent> Events { get; }

    /// <summary>Completes when the engine can no longer continue the conversation.</summary>
    Task Completion { get; }

    /// <summary>Speaks a short fixed notice, such as an error.</summary>
    Task SpeakNoticeAsync(string text, CancellationToken cancellationToken);
}

/// <summary>Shared event channel and lifetime plumbing for engines.</summary>
public abstract class VoiceEngineBase : IVoiceEngine
{
    private readonly Channel<VoiceEngineEvent> _events = Channel.CreateUnbounded<VoiceEngineEvent>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected readonly CancellationTokenSource Lifetime = new();

    public abstract string Name { get; }
    public abstract string Description { get; }
    public ChannelReader<VoiceEngineEvent> Events => _events.Reader;
    public Task Completion => _completion.Task;

    public abstract Task StartAsync(VoiceEngineContext context, CancellationToken cancellationToken);
    public abstract void PushMicrophone(ReadOnlySpan<short> pcm24, double capturedAt);
    public abstract Task SpeakNoticeAsync(string text, CancellationToken cancellationToken);

    protected void Emit(VoiceEngineEvent evt) => _events.Writer.TryWrite(evt);

    protected void Complete(string? error = null)
    {
        if (error is not null) Emit(new VoiceEngineEvent.Failed(error, true));
        _completion.TrySetResult();
    }

    protected static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() /
                                     (double)System.Diagnostics.Stopwatch.Frequency;

    public virtual async ValueTask DisposeAsync()
    {
        if (!Lifetime.IsCancellationRequested) await Lifetime.CancelAsync();
        _events.Writer.TryComplete();
        _completion.TrySetResult();
        Lifetime.Dispose();
        GC.SuppressFinalize(this);
    }
}
