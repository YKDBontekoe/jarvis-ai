using System.Text.Json;

namespace Jarvis.Application.Speech;

public sealed record RealtimeTool(string Name, string? Description, JsonElement Parameters);

/// <param name="TurnDetection">server-vad, semantic-vad or disabled.</param>
public sealed record RealtimeSessionConfig(
    string Instructions,
    string? Voice,
    IReadOnlyList<RealtimeTool> Tools,
    int SampleRate,
    string TurnDetection,
    int? SilenceDurationMs = null);

/// <summary>A normalized realtime server event (AI SDK realtime v4 event names).</summary>
public sealed record RealtimeEvent(
    string Type,
    string? ResponseId = null,
    string? ItemId = null,
    string? Delta = null,
    string? Transcript = null,
    string? CallId = null,
    string? Name = null,
    string? Arguments = null,
    string? Message = null,
    string? Status = null);

public static class RealtimeEventTypes
{
    public const string SessionCreated = "session-created";
    public const string SpeechStarted = "speech-started";
    public const string SpeechStopped = "speech-stopped";
    public const string InputTranscript = "input-transcription-completed";
    public const string ResponseCreated = "response-created";
    public const string ResponseDone = "response-done";
    public const string AudioDelta = "audio-delta";
    public const string AudioDone = "audio-done";
    public const string TranscriptDelta = "audio-transcript-delta";
    public const string TranscriptDone = "audio-transcript-done";
    public const string TextDelta = "text-delta";
    public const string FunctionCall = "function-call-arguments-done";
    public const string Error = "error";
}

/// <summary>One live speech-to-speech session with a realtime model.</summary>
public interface IRealtimeVoiceConnection : IAsyncDisposable
{
    string Provider { get; }
    string Model { get; }

    ValueTask ConfigureAsync(RealtimeSessionConfig config, CancellationToken cancellationToken);
    ValueTask AppendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken);
    ValueTask CommitAudioAsync(CancellationToken cancellationToken);
    ValueTask CreateResponseAsync(CancellationToken cancellationToken);
    ValueTask CancelResponseAsync(CancellationToken cancellationToken);
    ValueTask SendToolResultAsync(string callId, string name, string output, CancellationToken cancellationToken);

    /// <summary>Tells the model how much of its spoken reply the user actually heard before interrupting.</summary>
    ValueTask TruncateAsync(string itemId, int audioEndMs, CancellationToken cancellationToken);

    IAsyncEnumerable<RealtimeEvent> ReadEventsAsync(CancellationToken cancellationToken);
}

public interface IRealtimeVoiceProvider
{
    Task<IRealtimeVoiceConnection> ConnectAsync(CancellationToken cancellationToken);
}
