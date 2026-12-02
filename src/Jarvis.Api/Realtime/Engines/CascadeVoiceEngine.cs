using System.Text;
using System.Threading.Channels;
using Jarvis.Agents;
using Jarvis.Agents.Speech;
using Jarvis.Agents.Voice;
using Jarvis.Application.Settings;
using Jarvis.Application.Speech;
using Microsoft.Extensions.AI;

namespace Jarvis.Api.Realtime.Engines;

public sealed record CascadeOptions(bool Speculation = true, bool Backchannels = true, string? Voice = null,
    string? Language = null);

/// <summary>
/// The streaming voice pipeline: continuous speech-to-text, the voice language model, and incremental
/// text-to-speech, all over connections opened before they are needed.
/// <para>
/// Turn-taking is Jarvis' own: an energy VAD and the live transcript feed a <see cref="TurnDetector"/> that ends a
/// finished sentence after a short pause and waits for "and…" or "um". During the pause the reply is already
/// being generated (speculation) into muted audio; when the turn is committed with the same words the audio is
/// released at once, otherwise it is discarded. Tool calls never run during speculation (<see cref="ToolGate"/>).
/// </para>
/// <para>
/// Speech over the reply first pauses playback (<see cref="VoiceEngineEvent.PlaybackHold"/>) within one VAD frame
/// window and only becomes an interruption once it is sustained, so a cough does not cut Jarvis off.
/// </para>
/// All state lives on one loop fed by a channel, so microphone, transcript, model and audio callbacks never race.
/// </summary>
public sealed class CascadeVoiceEngine : VoiceEngineBase
{
    private const int SttRate = 16_000;
    private const double InterruptAfterMs = 240;
    private const double MaxSpeculationAgeSeconds = 8;
    private static readonly string[] AcknowledgmentPhrases = ["Mm-hm.", "Okay.", "Right."];
    private const string FillerPhrase = "One moment.";

    private readonly ISpeechTranscriber _transcriber;
    private readonly ISpeechSynthesizer _synthesizer;
    private readonly Func<VoiceEngineContext, IVoiceTurnModel> _modelFactory;
    private readonly Func<CancellationToken, Task<IReadOnlyList<ChatMessage>>> _loadHistory;
    private readonly CascadeOptions _options;
    private readonly ILogger _logger;
    private readonly Channel<object> _loop = Channel.CreateUnbounded<object>(new UnboundedChannelOptions
    {
        SingleReader = true
    });
    private readonly Channel<byte[]> _sttOut = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly WarmPool<IStreamingSynthesis> _warmSynthesis = new();
    private readonly VoiceActivityDetector _vad = new();
    private readonly TurnDetector _turns = new();
    private readonly BackchannelPolicy _backchannel = new();
    private readonly List<ChatMessage> _history = [];
    private readonly List<string> _finals = [];
    private readonly List<short> _sttBuffer = new(SttRate / 5);
    private readonly List<short[]> _acknowledgments = [];
    private short[]? _filler;

    private IStreamingTranscription? _stt;
    private IVoiceTurnModel? _model;
    private string _partial = "";
    private double? _userTurnStartedAt;
    private double? _speechEndedAt;
    private double? _holdStartedAt;
    private double _audioEndsAt;
    private bool _awaitingBatchFinal;
    private bool _considering;
    private int _epoch;
    private Turn? _speculative;
    private Turn? _active;
    private int _nextTurnId;

    private sealed class Turn(int id, string input, bool speculative)
    {
        public int Id { get; } = id;
        public string Input { get; } = input;
        public bool Speculative { get; } = speculative;
        public int Epoch { get; set; }
        public bool Confirmed { get; set; }
        public double StartedAt { get; } = Now();
        public ToolGate Gate { get; } = new();
        public CancellationTokenSource Cancel { get; } = new();
        public StringBuilder Text { get; } = new();
        public List<short[]> MutedAudio { get; } = [];
        public bool LlmDone { get; set; }
        public bool AudioStarted { get; set; }
        public bool Closed { get; set; }
        public IStreamingSynthesis? Synthesis { get; set; }
        public VoiceTurnTimeline? Timeline { get; set; }
    }

    private sealed record MicFrame(short[] Pcm, double At);
    private sealed record SttEvent(TranscriptionEvent Event);
    private sealed record LlmDelta(int TurnId, string Text, double At);
    private sealed record LlmDone(int TurnId, Exception? Error);
    private sealed record TtsAudio(int TurnId, short[] Pcm, double At);
    private sealed record ToolSlow(int TurnId);

    public CascadeVoiceEngine(ISpeechTranscriber transcriber, ISpeechSynthesizer synthesizer,
        Func<VoiceEngineContext, IVoiceTurnModel> modelFactory,
        Func<CancellationToken, Task<IReadOnlyList<ChatMessage>>> loadHistory, CascadeOptions options, ILogger logger)
    {
        _transcriber = transcriber;
        _synthesizer = synthesizer;
        _modelFactory = modelFactory;
        _loadHistory = loadHistory;
        _options = options;
        _logger = logger;
    }

    public override string Name => VoiceEngines.Cascade;

    public override string Description =>
        $"stt:{_transcriber.Provider}/{_transcriber.Model} tts:{_synthesizer.Provider}/{_synthesizer.Model}";

    public override async Task StartAsync(VoiceEngineContext context, CancellationToken cancellationToken)
    {
        _model = _modelFactory(context);
        // Open the transcription socket, warm one synthesis socket and load history concurrently.
        var stt = _transcriber.SupportsStreaming
            ? _transcriber.OpenStreamAsync(SttRate, _options.Language, cancellationToken)
            : Task.FromResult<IStreamingTranscription>(
                new BufferedTranscriptionStream(_transcriber, SttRate, _options.Language));
        _warmSynthesis.Warm("tts", OpenSynthesisAsync);
        var history = LoadHistorySafelyAsync(cancellationToken);
        _stt = await stt;
        _history.AddRange(await history);
        _ = Task.Run(SendTranscriptionAudioAsync);
        _ = Task.Run(ReadTranscriptionAsync);
        _ = Task.Run(RunLoopAsync);
        if (_options.Backchannels) _ = Task.Run(PrepareClipsAsync);
    }

    private Task<IStreamingSynthesis> OpenSynthesisAsync(CancellationToken cancellationToken) =>
        _synthesizer.OpenStreamAsync(_options.Voice, VoicePcm.Rate, cancellationToken);

    private async Task<IReadOnlyList<ChatMessage>> LoadHistorySafelyAsync(CancellationToken cancellationToken)
    {
        try { return await _loadHistory(cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Could not load conversation history for voice.");
            return [];
        }
    }

    public override void PushMicrophone(ReadOnlySpan<short> pcm24, double capturedAt) =>
        _loop.Writer.TryWrite(new MicFrame(pcm24.ToArray(), capturedAt));

    public override async Task SpeakNoticeAsync(string text, CancellationToken cancellationToken)
    {
        try
        {
            var clip = await SynthesizeClipAsync(text, cancellationToken);
            if (clip is not null) Emit(new VoiceEngineEvent.Backchannel(clip));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogDebug(exception, "Could not speak a voice notice.");
        }
    }

    private async Task RunLoopAsync()
    {
        try
        {
            await foreach (var item in _loop.Reader.ReadAllAsync(Lifetime.Token))
            {
                try
                {
                    switch (item)
                    {
                        case MicFrame frame: OnMicrophone(frame); break;
                        case SttEvent stt: OnTranscription(stt.Event); break;
                        case LlmDelta delta: OnLlmDelta(delta); break;
                        case LlmDone done: OnLlmDone(done); break;
                        case TtsAudio audio: OnTtsAudio(audio); break;
                        case ToolSlow slow: OnToolSlow(slow); break;
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger.LogWarning(exception, "The voice pipeline skipped an event.");
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    // ── Microphone, VAD and turn-taking ──────────────────────────────────────────────────────────────────────

    private void OnMicrophone(MicFrame frame)
    {
        QueueForTranscription(frame.Pcm);
        var wasSilentMs = _vad.SilenceMs;
        var transition = _vad.Process(frame.Pcm, VoicePcm.Rate);
        var now = frame.At;

        if (transition == VadTransition.Started)
        {
            // Speech began with the first of the loud frames the detector needed to be sure.
            var detectedAt = now - (VoiceActivityDetector.StartFrames - 1) * frame.Pcm.Length / (double)VoicePcm.Rate;
            if (AssistantAudible(now))
            {
                _holdStartedAt = detectedAt;
                Emit(new VoiceEngineEvent.PlaybackHold(detectedAt));
            }
            if (_considering)
            {
                _considering = false;
                Emit(new VoiceEngineEvent.Considering(false, now));
            }
            if (UserText().Length > 0 && _active is null)
            {
                // The user resumed after a pause: that pause was mid-turn, and any speculation is stale.
                _turns.RecordMidTurnPause(wasSilentMs);
                DiscardSpeculation();
            }
            _userTurnStartedAt ??= detectedAt;
            if (UserText().Length == 0) _backchannel.NewTurn();
            return;
        }

        if (_vad.IsSpeaking)
        {
            if (_holdStartedAt is { } heldAt && _vad.SpeechMs >= InterruptAfterMs) Interrupt(heldAt);
            return;
        }

        if (transition == VadTransition.Ended)
        {
            _speechEndedAt = now - _vad.SilenceMs / 1000;
            if (_holdStartedAt is not null)
            {
                // Too short to be an interruption (a cough, a word to someone else): carry on.
                _holdStartedAt = null;
                Emit(new VoiceEngineEvent.PlaybackResume());
            }
        }

        EvaluateTurn(now);
    }

    private void EvaluateTurn(double now)
    {
        if (_userTurnStartedAt is null) return;
        var text = UserText();
        var silence = _vad.SilenceMs;

        if (!_transcriber.SupportsStreaming)
        {
            // Batch transcription has no live words: end the turn on silence alone, then wait for the final text.
            if (!_awaitingBatchFinal && _speechEndedAt is not null && silence >= TurnDetector.UnknownMs)
            {
                _awaitingBatchFinal = true;
                _ = CommitTranscriptionAsync();
            }
            return;
        }

        if (text.Length == 0) return;
        if (!_considering && !_vad.IsSpeaking && TurnDetector.Assess(text) == Completeness.Complete &&
            !AssistantAudible(now))
        {
            _considering = true;
            Emit(new VoiceEngineEvent.Considering(true, now));
        }
        if (_options.Speculation && _speculative is null && _active is not { Confirmed: false } &&
            TurnDetector.MaySpeculate(text, silence))
            _speculative = StartTurn(text, speculative: true);

        if (_options.Backchannels && _acknowledgments.Count > 0 && _userTurnStartedAt is { } started &&
            _backchannel.ShouldAcknowledge(now, (now - started) * 1000, silence, text, AssistantAudible(now)))
            Emit(new VoiceEngineEvent.Backchannel(_acknowledgments[Random.Shared.Next(_acknowledgments.Count)]));

        if (_turns.IsTurnOver(text, silence)) CommitTurn(text, now);
    }

    private async Task CommitTranscriptionAsync()
    {
        try { await _stt!.CommitAsync(Lifetime.Token); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogDebug(exception, "Could not commit the transcription.");
            _awaitingBatchFinal = false;
        }
    }

    private void CommitTurn(string text, double now)
    {
        var timeline = new VoiceTurnTimeline(Name, _epoch + 1)
        {
            SpeechEndAt = _speechEndedAt ?? now, CommittedAt = Now(), SttFinalAt = Now()
        };
        // A new committed turn replaces whatever Jarvis was still saying.
        if (_active is { Closed: false } previous && previous != _speculative) CloseTurn(previous, interrupted: true);

        Turn turn;
        if (_speculative is { } speculative && TurnDetector.SameIntent(speculative.Input, text) &&
            Now() - speculative.StartedAt < MaxSpeculationAgeSeconds)
        {
            turn = speculative;
            timeline.Speculative = true;
            timeline.LlmStartedAt = speculative.Timeline?.LlmStartedAt;
            timeline.LlmFirstTokenAt = speculative.Timeline?.LlmFirstTokenAt;
            timeline.TtsFirstAudioAt = speculative.Timeline?.TtsFirstAudioAt;
        }
        else
        {
            if (_speculative is not null) timeline.SpeculationDiscarded = true;
            DiscardSpeculation();
            turn = StartTurn(text, speculative: false);
            timeline.LlmStartedAt = turn.Timeline?.LlmStartedAt;
        }
        _speculative = null;
        _active = turn;
        turn.Timeline = timeline;
        turn.Confirmed = true;
        turn.Epoch = ++_epoch;
        turn.Gate.Confirm();

        Emit(new VoiceEngineEvent.UserTranscript(text, true));
        Emit(new VoiceEngineEvent.TurnStarted(turn.Epoch, timeline));
        _history.Add(new ChatMessage(ChatRole.User, text));

        // Release what the speculation already produced.
        if (turn.Text.Length > 0) Emit(new VoiceEngineEvent.AssistantTranscript(turn.Text.ToString(), false));
        foreach (var pcm in turn.MutedAudio) EmitAudio(turn, pcm);
        turn.MutedAudio.Clear();
        if (turn.LlmDone) FinishTurn(turn);

        ResetUserTurn();
    }

    private void ResetUserTurn()
    {
        _considering = false;
        _finals.Clear();
        _partial = "";
        _userTurnStartedAt = null;
        _speechEndedAt = null;
        _awaitingBatchFinal = false;
    }

    private string UserText()
    {
        var builder = new StringBuilder();
        foreach (var segment in _finals) builder.Append(segment.Trim()).Append(' ');
        builder.Append(_partial.Trim());
        return builder.ToString().Trim();
    }

    private void Interrupt(double detectedAt)
    {
        _holdStartedAt = null;
        var epoch = ++_epoch;
        Emit(new VoiceEngineEvent.Interrupted(epoch, detectedAt));
        _audioEndsAt = 0;
        if (_active is { Closed: false } active) CloseTurn(active, interrupted: true);
    }

    private bool AssistantAudible(double now) => now < _audioEndsAt + 0.15;

    // ── Transcription ────────────────────────────────────────────────────────────────────────────────────────

    private void QueueForTranscription(short[] pcm24)
    {
        _sttBuffer.AddRange(SpeechAudio.Resample(pcm24, VoicePcm.Rate, SttRate));
        if (_sttBuffer.Count < SttRate / 20) return; // send every 50 ms
        _sttOut.Writer.TryWrite(SpeechAudio.ToBytes(_sttBuffer.ToArray()));
        _sttBuffer.Clear();
    }

    private async Task SendTranscriptionAudioAsync()
    {
        try
        {
            await foreach (var chunk in _sttOut.Reader.ReadAllAsync(Lifetime.Token))
                await _stt!.SendAudioAsync(chunk, Lifetime.Token);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException) { }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "The speech-to-text connection was lost.");
            Complete("The speech-to-text connection was lost.");
        }
    }

    private async Task ReadTranscriptionAsync()
    {
        try
        {
            await foreach (var evt in _stt!.ReadEventsAsync(Lifetime.Token))
                _loop.Writer.TryWrite(new SttEvent(evt));
            if (!Lifetime.IsCancellationRequested) Complete("The speech-to-text connection closed.");
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException) { }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Speech-to-text failed.");
            Complete("Speech-to-text failed.");
        }
    }

    private void OnTranscription(TranscriptionEvent evt)
    {
        var now = Now();
        switch (evt)
        {
            case TranscriptionEvent.Partial partial:
                if (AssistantAudible(now) && _active is { } speaking &&
                    VoiceSpeech.IsEcho(partial.Text, speaking.Text.ToString()))
                    return;
                _partial = partial.Text;
                if (_partial.Length > 0)
                {
                    _userTurnStartedAt ??= now;
                    Emit(new VoiceEngineEvent.UserTranscript(UserText(), false));
                }
                break;
            case TranscriptionEvent.Final final:
                if (string.IsNullOrWhiteSpace(final.Text))
                {
                    _awaitingBatchFinal = false;
                    return;
                }
                if (_active is { } current && VoiceSpeech.IsEcho(final.Text, current.Text.ToString())) return;
                _finals.Add(final.Text);
                _partial = "";
                _userTurnStartedAt ??= now;
                if (_awaitingBatchFinal) CommitTurn(UserText(), now);
                else
                {
                    Emit(new VoiceEngineEvent.UserTranscript(UserText(), false));
                    EvaluateTurn(now);
                }
                break;
            case TranscriptionEvent.Failed failed:
                _awaitingBatchFinal = false;
                _logger.LogWarning("Speech-to-text reported: {Message}", failed.Message);
                Emit(new VoiceEngineEvent.Failed("I didn't catch that.", false));
                break;
        }
    }

    // ── Reply generation ─────────────────────────────────────────────────────────────────────────────────────

    private Turn StartTurn(string input, bool speculative)
    {
        var turn = new Turn(++_nextTurnId, input, speculative)
        {
            Timeline = new VoiceTurnTimeline(Name, 0) { LlmStartedAt = Now(), Speculative = speculative }
        };
        var history = _history.ToArray();
        _ = Task.Run(() => GenerateAsync(turn, history));
        return turn;
    }

    private async Task GenerateAsync(Turn turn, IReadOnlyList<ChatMessage> history)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(turn.Cancel.Token, Lifetime.Token);
        var ct = linked.Token;
        Exception? error = null;
        Task? reader = null;
        try
        {
            turn.Synthesis = await _warmSynthesis.TakeAsync("tts", OpenSynthesisAsync, ct);
            reader = ReadSynthesisAsync(turn, turn.Synthesis, ct);
            turn.Gate.ToolStarted += tool => _ = SignalSlowToolAsync(turn.Id);
            var pending = new StringBuilder();
            var first = true;
            await foreach (var delta in _model!.StreamReplyAsync(history, turn.Input, turn.Gate, ct))
            {
                _loop.Writer.TryWrite(new LlmDelta(turn.Id, delta, Now()));
                pending.Append(delta);
                while (TextChunker.TakeChunk(pending, first) is { } chunk)
                {
                    first = false;
                    await turn.Synthesis.SendTextAsync(chunk, ct);
                }
            }
            if (pending.Length > 0) await turn.Synthesis.SendTextAsync(pending.ToString(), ct);
            await turn.Synthesis.CompleteAsync(ct);
            await reader;
        }
        catch (OperationCanceledException) when (turn.Cancel.IsCancellationRequested || Lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            error = exception;
        }
        finally
        {
            if (turn.Synthesis is { } synthesis)
            {
                if (turn.Cancel.IsCancellationRequested) await synthesis.AbortAsync();
                await synthesis.DisposeAsync();
            }
        }
        _loop.Writer.TryWrite(new LlmDone(turn.Id, error));
    }

    private async Task ReadSynthesisAsync(Turn turn, IStreamingSynthesis synthesis, CancellationToken ct)
    {
        await foreach (var chunk in synthesis.ReadAudioAsync(ct))
        {
            var samples = SpeechAudio.ToSamples(chunk.Pcm);
            if (chunk.SampleRate != VoicePcm.Rate)
                samples = SpeechAudio.Resample(samples, chunk.SampleRate, VoicePcm.Rate);
            _loop.Writer.TryWrite(new TtsAudio(turn.Id, samples, Now()));
        }
    }

    private async Task SignalSlowToolAsync(int turnId)
    {
        try
        {
            await Task.Delay(700, Lifetime.Token);
            _loop.Writer.TryWrite(new ToolSlow(turnId));
        }
        catch (OperationCanceledException) { }
    }

    private Turn? Find(int id) =>
        _active?.Id == id ? _active : _speculative?.Id == id ? _speculative : null;

    private void OnLlmDelta(LlmDelta delta)
    {
        if (Find(delta.TurnId) is not { Closed: false } turn) return;
        turn.Timeline!.LlmFirstTokenAt ??= delta.At;
        turn.Text.Append(delta.Text);
        if (turn.Confirmed) Emit(new VoiceEngineEvent.AssistantTranscript(turn.Text.ToString(), false));
    }

    private void OnTtsAudio(TtsAudio audio)
    {
        if (Find(audio.TurnId) is not { Closed: false } turn) return;
        turn.Timeline!.TtsFirstAudioAt ??= audio.At;
        if (turn.Confirmed) EmitAudio(turn, audio.Pcm);
        else turn.MutedAudio.Add(audio.Pcm);
    }

    private void EmitAudio(Turn turn, short[] pcm)
    {
        var now = Now();
        _audioEndsAt = Math.Max(_audioEndsAt, now) + pcm.Length / (double)VoicePcm.Rate;
        turn.AudioStarted = true;
        Emit(new VoiceEngineEvent.AssistantAudio(pcm, turn.Epoch));
    }

    private void OnToolSlow(ToolSlow slow)
    {
        if (Find(slow.TurnId) is { Confirmed: true, Closed: false, AudioStarted: false } && _filler is { } filler)
            Emit(new VoiceEngineEvent.Backchannel(filler));
    }

    private void OnLlmDone(LlmDone done)
    {
        if (Find(done.TurnId) is not { Closed: false } turn) return;
        turn.LlmDone = true;
        if (done.Error is not null)
        {
            _logger.LogWarning(done.Error, "The voice reply failed (language model or speech synthesis).");
            if (turn.Confirmed)
            {
                Emit(new VoiceEngineEvent.Failed("I could not answer that just now.", false));
                CloseTurn(turn, interrupted: false);
            }
            else DiscardSpeculation();
            return;
        }
        if (turn.Confirmed) FinishTurn(turn);
    }

    private void FinishTurn(Turn turn)
    {
        var text = turn.Text.ToString().Trim();
        if (text.Length > 0)
        {
            Emit(new VoiceEngineEvent.AssistantTranscript(text, true));
            _history.Add(new ChatMessage(ChatRole.Assistant, text));
        }
        Emit(new VoiceEngineEvent.ResponseDone(turn.Epoch));
        turn.Closed = true;
        if (_history.Count > 40) _history.RemoveRange(0, _history.Count - 40);
    }

    private void CloseTurn(Turn turn, bool interrupted)
    {
        if (turn.Closed) return;
        turn.Closed = true;
        turn.Cancel.Cancel();
        var text = turn.Text.ToString().Trim();
        if (turn.Confirmed && text.Length > 0)
        {
            Emit(new VoiceEngineEvent.AssistantTranscript(text, true, interrupted));
            _history.Add(new ChatMessage(ChatRole.Assistant, interrupted ? text + " …" : text));
        }
        if (turn.Confirmed) Emit(new VoiceEngineEvent.ResponseDone(turn.Epoch));
    }

    private void DiscardSpeculation()
    {
        if (_speculative is not { } speculative) return;
        _speculative = null;
        speculative.Closed = true;
        speculative.Cancel.Cancel();
        speculative.MutedAudio.Clear();
    }

    // ── Clips ───────────────────────────────────────────────────────────────────────────────────────────────

    private async Task PrepareClipsAsync()
    {
        foreach (var phrase in AcknowledgmentPhrases)
            if (await SynthesizeClipSafelyAsync(phrase) is { } clip)
                _acknowledgments.Add(clip);
        _filler = await SynthesizeClipSafelyAsync(FillerPhrase);
    }

    private async Task<short[]?> SynthesizeClipSafelyAsync(string text)
    {
        try { return await SynthesizeClipAsync(text, Lifetime.Token); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogDebug(exception, "Could not prepare the voice clip '{Text}'.", text);
            return null;
        }
    }

    private async Task<short[]?> SynthesizeClipAsync(string text, CancellationToken cancellationToken)
    {
        var clip = await _synthesizer.SynthesizeAsync(new SpeechSynthesisRequest(text, _options.Voice,
            SpeechAudioFormat.Wav), cancellationToken);
        if (SpeechAudio.FromWav(clip.Audio) is not { } wav) return null;
        var samples = SpeechAudio.ToSamples(wav.Pcm);
        return wav.SampleRate == VoicePcm.Rate ? samples : SpeechAudio.Resample(samples, wav.SampleRate, VoicePcm.Rate);
    }

    public override async ValueTask DisposeAsync()
    {
        _loop.Writer.TryComplete();
        _sttOut.Writer.TryComplete();
        DiscardSpeculation();
        if (_active is { } active) active.Cancel.Cancel();
        if (_stt is not null) await _stt.DisposeAsync();
        await _warmSynthesis.DisposeAsync();
        if (_synthesizer is IAsyncDisposable synthesizer) await synthesizer.DisposeAsync();
        await base.DisposeAsync();
    }
}
