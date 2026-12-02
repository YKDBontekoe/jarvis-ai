namespace Jarvis.Application.Speech;

/// <summary>An audio encoding. PCM is always signed 16-bit little-endian mono.</summary>
public sealed record SpeechAudioFormat(string MediaType, int? SampleRate = null)
{
    public static SpeechAudioFormat Pcm(int sampleRate) => new("audio/pcm", sampleRate);
    public static SpeechAudioFormat Mp3 { get; } = new("audio/mpeg");
    public static SpeechAudioFormat Wav { get; } = new("audio/wav");
    public bool IsPcm => MediaType == "audio/pcm";
}

public sealed record SpeechSynthesisRequest(string Text, string? Voice, SpeechAudioFormat Format,
    string? Language = null, double? Speed = null);

public sealed record SynthesizedSpeech(byte[] Audio, SpeechAudioFormat Format);

public sealed record SpeechTranscript(string Text, string? Language, double? DurationSeconds);

/// <summary>A chunk of synthesized PCM, tagged with the reply (context) it belongs to.</summary>
public sealed record SpeechAudioChunk(byte[] Pcm, int SampleRate, string? ContextId = null);

public abstract record TranscriptionEvent
{
    /// <summary>The current, still changing guess for the utterance in progress.</summary>
    public sealed record Partial(string Text) : TranscriptionEvent;

    /// <summary>A committed segment; it will not change any more.</summary>
    public sealed record Final(string Text) : TranscriptionEvent;

    public sealed record Failed(string Message) : TranscriptionEvent;
}

/// <summary>Text to speech for one provider and model.</summary>
public interface ISpeechSynthesizer
{
    string Provider { get; }
    string Model { get; }

    /// <summary>Whole-clip synthesis, for read-aloud and previews.</summary>
    Task<SynthesizedSpeech> SynthesizeAsync(SpeechSynthesisRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Opens an incremental synthesis stream: text goes in as it is generated, PCM comes out as soon as the model
    /// produces it. Implementations may hand out a connection that was opened ahead of time.
    /// </summary>
    Task<IStreamingSynthesis> OpenStreamAsync(string? voice, int sampleRate, CancellationToken cancellationToken);
}

public interface IStreamingSynthesis : IAsyncDisposable
{
    ValueTask SendTextAsync(string delta, CancellationToken cancellationToken);

    /// <summary>No more text follows; the remaining audio is flushed.</summary>
    ValueTask CompleteAsync(CancellationToken cancellationToken);

    /// <summary>Ends the stream immediately (barge-in). Audio not yet read is dropped.</summary>
    ValueTask AbortAsync();

    IAsyncEnumerable<SpeechAudioChunk> ReadAudioAsync(CancellationToken cancellationToken);
}

/// <summary>Speech to text for one provider and model.</summary>
public interface ISpeechTranscriber
{
    string Provider { get; }
    string Model { get; }

    Task<SpeechTranscript> TranscribeAsync(byte[] audio, string mediaType, string? language,
        CancellationToken cancellationToken);

    /// <summary>True when the model transcribes a live stream (WebSocket).</summary>
    bool SupportsStreaming { get; }

    /// <summary>Opens a continuous transcription stream of 16-bit mono PCM at <paramref name="sampleRate"/>.</summary>
    Task<IStreamingTranscription> OpenStreamAsync(int sampleRate, string? language,
        CancellationToken cancellationToken);
}

public interface IStreamingTranscription : IAsyncDisposable
{
    ValueTask SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken);

    /// <summary>Asks the provider to finalize the current utterance now, where the protocol supports it.</summary>
    ValueTask CommitAsync(CancellationToken cancellationToken);

    IAsyncEnumerable<TranscriptionEvent> ReadEventsAsync(CancellationToken cancellationToken);
}
