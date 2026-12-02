using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Jarvis.Agents;
using Jarvis.Agents.Speech;
using Jarvis.Agents.Voice;
using Jarvis.Api.Realtime;
using Jarvis.Api.Realtime.Engines;
using Jarvis.Application.Speech;
using LiveKit.Rtc;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jarvis.UnitTests;

public sealed class VoiceConversationTests
{
    private const int Rate = 24_000;
    private const int FrameSamples = Rate / 50; // 20 ms

    [Fact]
    public void Vad_starts_on_sustained_speech_and_ends_after_a_real_pause()
    {
        var vad = new VoiceActivityDetector();
        for (var i = 0; i < 25; i++) Assert.Equal(VadTransition.None, vad.Process(Noise(80), Rate));

        var transitions = new List<VadTransition>();
        for (var i = 0; i < 20; i++) transitions.Add(vad.Process(Tone(6000), Rate));
        Assert.Equal(VadTransition.Started, transitions[VoiceActivityDetector.StartFrames - 1]);
        Assert.True(vad.IsSpeaking);

        // A 40 ms dip inside a word does not end speech; 100 ms of quiet does.
        Assert.Equal(VadTransition.None, vad.Process(Noise(80), Rate));
        Assert.Equal(VadTransition.None, vad.Process(Noise(80), Rate));
        Assert.Equal(VadTransition.None, vad.Process(Tone(6000), Rate));
        var ended = Enumerable.Range(0, 6).Select(_ => vad.Process(Noise(80), Rate)).ToList();
        Assert.Contains(VadTransition.Ended, ended);
        Assert.False(vad.IsSpeaking);
    }

    [Theory]
    [InlineData("What's the weather tomorrow?", Completeness.Complete)]
    [InlineData("Set a reminder for nine and", Completeness.Incomplete)]
    [InlineData("I was thinking, um", Completeness.Incomplete)]
    [InlineData("Remind me to call mum", Completeness.Unknown)]
    [InlineData("so,", Completeness.Incomplete)]
    [InlineData("Well...", Completeness.Incomplete)]
    public void Turn_detector_reads_whether_a_sentence_is_finished(string text, Completeness expected) =>
        Assert.Equal(expected, TurnDetector.Assess(text));

    [Fact]
    public void Finished_sentences_end_after_a_short_pause_and_trailing_words_wait()
    {
        var turns = new TurnDetector();
        Assert.True(turns.IsTurnOver("What time is it?", 320));
        Assert.False(turns.IsTurnOver("Add milk and", 700));
        Assert.True(turns.IsTurnOver("Add milk and", 1_200));
        Assert.False(turns.IsTurnOver("Remind me to call mum", 400));
        Assert.True(turns.IsTurnOver("Remind me to call mum", 650));
    }

    [Fact]
    public void Turn_detector_adapts_to_a_speaker_who_pauses_briefly()
    {
        var turns = new TurnDetector();
        for (var i = 0; i < 8; i++) turns.RecordMidTurnPause(120);
        Assert.Equal(TurnDetector.MinimumCompleteMs, turns.CompleteMs);

        var slow = new TurnDetector();
        for (var i = 0; i < 8; i++) slow.RecordMidTurnPause(420);
        Assert.Equal(500, slow.CompleteMs);
    }

    [Theory]
    [InlineData("what's the weather tomorrow", "What's the weather tomorrow?", true)]
    [InlineData("what's the weather tomorrow", "What is the weather tomorrow", true)]
    [InlineData("um what's the weather", "what's the weather", true)]
    [InlineData("what's the weather", "what's the weather in Paris on Friday", false)]
    [InlineData("call mum", "call dad", false)]
    public void Speculation_is_kept_only_for_the_same_request(string speculated, string final, bool same) =>
        Assert.Equal(same, TurnDetector.SameIntent(speculated, final));

    [Fact]
    public void Backchannels_are_rare_and_only_in_long_unfinished_turns()
    {
        var policy = new BackchannelPolicy();
        policy.NewTurn();
        Assert.False(policy.ShouldAcknowledge(10, 2_000, 500, "so I was", false));
        Assert.False(policy.ShouldAcknowledge(10, 5_000, 500, "so I was", assistantSpeaking: true));
        Assert.False(policy.ShouldAcknowledge(10, 5_000, 500, "That is all.", false));
        Assert.True(policy.ShouldAcknowledge(10, 5_000, 500, "so I was thinking that", false));
        Assert.False(policy.ShouldAcknowledge(11, 6_000, 500, "and then we", false)); // once per turn
        policy.NewTurn();
        Assert.False(policy.ShouldAcknowledge(12, 6_000, 500, "and then we", false)); // too soon
        Assert.True(policy.ShouldAcknowledge(20, 6_000, 500, "and then we", false));
    }

    [Fact]
    public void Text_chunker_flushes_the_first_clause_early_and_then_whole_sentences()
    {
        var buffer = new StringBuilder("Sure, the weather in Amsterdam tomorrow looks");
        Assert.Null(TextChunker.TakeChunk(buffer, first: false));
        Assert.Equal("Sure,", TextChunker.TakeChunk(buffer, first: true, firstWords: 3)?.Trim());
        buffer.Append(" mild. It's 3.5 degrees at dawn, warming up");
        Assert.Equal("the weather in Amsterdam tomorrow looks mild.", TextChunker.TakeChunk(buffer, first: false)?.Trim());
        Assert.Null(TextChunker.TakeChunk(buffer, first: false));
        Assert.Equal(" It's 3.5 degrees at dawn, warming up", buffer.ToString());
    }

    [Fact]
    public void Wav_round_trips_and_resampling_keeps_duration()
    {
        var pcm = SpeechAudio.ToBytes(Tone(3000, 2400));
        var wav = SpeechAudio.ToWav(pcm, Rate);
        var back = SpeechAudio.FromWav(wav);
        Assert.NotNull(back);
        Assert.Equal(Rate, back.Value.SampleRate);
        Assert.Equal(pcm, back.Value.Pcm);
        Assert.Equal(1600, SpeechAudio.Resample(Tone(3000, 2400), Rate, 16_000).Length);
    }

    [Fact]
    public async Task Paced_output_drops_old_epochs_and_resumes_after_a_hold_without_losing_audio()
    {
        var sink = new RecordingSink();
        var now = 100.0;
        await using var output = new OrderedAudioOutput(sink, () => now);

        output.Enqueue(Frame(1), epoch: 1);
        output.Enqueue(Frame(2), epoch: 1);
        await WaitUntilAsync(() => sink.Played.Count >= 2);
        // Only ~120 ms may sit in LiveKit's buffer: the third 100 ms frame waits for the clock.
        output.Enqueue(Frame(3), epoch: 1);
        await Task.Delay(80, TestContext.Current.CancellationToken);
        Assert.Equal(2, sink.Played.Count);

        now += 0.15; // the first frame finished playing, the second is still in LiveKit's buffer
        output.Pause();
        Assert.Equal(1, sink.Clears);
        output.Resume();
        now += 0.3;
        await WaitUntilAsync(() => sink.Played.Count >= 4);
        Assert.Equal([1, 2, 2, 3], sink.Played.Take(4).Select(Marker));

        output.Enqueue(Frame(4), epoch: 1);
        output.DropBefore(2);
        output.Enqueue(Frame(5), epoch: 1);
        output.Enqueue(Frame(6), epoch: 2);
        now += 1;
        await WaitUntilAsync(() => sink.Played.Any(frame => Marker(frame) == 6));
        Assert.DoesNotContain(sink.Played, frame => Marker(frame) is 4 or 5);
    }

    [Fact]
    public void Codex_notifications_map_to_engine_events()
    {
        var transcript = "";
        IReadOnlyList<VoiceEngineEvent> Map(string json)
        {
            using var document = JsonDocument.Parse(json);
            return CodexRealtimeVoiceEngine.Translate(document.RootElement, ref transcript);
        }

        Assert.IsType<VoiceEngineEvent.UserTranscript>(Assert.Single(Map(
            """{"method":"thread/realtime/transcript/delta","params":{"role":"user","delta":"hel"}}""")));
        Map("""{"method":"thread/realtime/transcript/delta","params":{"role":"assistant","delta":"Hi "}}""");
        var delta = Assert.IsType<VoiceEngineEvent.AssistantTranscript>(Assert.Single(Map(
            """{"method":"thread/realtime/transcript/delta","params":{"role":"assistant","delta":"there"}}""")));
        Assert.Equal("Hi there", delta.Text);
        var done = Map("""{"method":"thread/realtime/transcript/done","params":{"role":"assistant","text":"Hi there."}}""");
        Assert.Equal("Hi there.", Assert.IsType<VoiceEngineEvent.AssistantTranscript>(done[0]).Text);
        Assert.IsType<VoiceEngineEvent.ResponseDone>(done[1]);
        var data = Convert.ToBase64String(new byte[] { 1, 0, 2, 0 });
        var audio = Map("{\"method\":\"thread/realtime/outputAudio/delta\",\"params\":{\"audio\":{\"data\":\"" + data +
                        "\",\"sampleRate\":24000,\"numChannels\":1}}}");
        Assert.Equal([1, 2], Assert.IsType<VoiceEngineEvent.AssistantAudio>(Assert.Single(audio)).Pcm);
        Assert.Empty(Map("""{"method":"thread/realtime/outputAudio/delta","params":{"audio":{"data":"AAA=","sampleRate":16000}}}"""));
        Assert.IsType<VoiceEngineEvent.Failed>(Assert.Single(Map(
            """{"method":"thread/realtime/error","params":{"message":"boom"}}""")));
    }

    [Fact]
    public async Task Cascade_releases_a_speculative_reply_the_moment_the_turn_is_committed()
    {
        var stt = new FakeTranscriber();
        var model = new FakeTurnModel("It is sunny and twelve degrees.");
        await using var engine = CreateEngine(stt, model);
        await engine.StartAsync(Context(), CancellationToken.None);

        await SpeakAsync(engine, 400);
        stt.Emit(new TranscriptionEvent.Partial("What's the weather tomorrow?"));
        await Task.Delay(30, TestContext.Current.CancellationToken);
        await SilenceAsync(engine, 200);
        // The reply is already being generated, but nothing is audible yet.
        await WaitUntilAsync(() => model.Calls == 1);
        Assert.DoesNotContain(Drain(engine), evt => evt is VoiceEngineEvent.AssistantAudio);

        await SilenceAsync(engine, 300);
        var events = await CollectUntilAsync(engine, evt => evt is VoiceEngineEvent.ResponseDone);
        var started = Assert.Single(events.OfType<VoiceEngineEvent.TurnStarted>());
        Assert.True(started.Timeline!.Speculative);
        Assert.Equal("What's the weather tomorrow?", events.OfType<VoiceEngineEvent.UserTranscript>().Last(e => e.Final).Text);
        Assert.Contains(events, evt => evt is VoiceEngineEvent.AssistantAudio { Epoch: 1 });
        Assert.Equal("It is sunny and twelve degrees.", events.OfType<VoiceEngineEvent.AssistantTranscript>().Last().Text);
        Assert.Equal(1, model.Calls);
    }

    [Fact]
    public async Task Cascade_discards_speculation_when_the_user_keeps_talking_and_never_runs_its_tools()
    {
        var stt = new FakeTranscriber();
        var model = new FakeTurnModel("Done.", callsTool: true);
        await using var engine = CreateEngine(stt, model);
        await engine.StartAsync(Context(), CancellationToken.None);

        await SpeakAsync(engine, 400);
        stt.Emit(new TranscriptionEvent.Partial("Send the email to Anna."));
        await Task.Delay(30, TestContext.Current.CancellationToken);
        await SilenceAsync(engine, 180);
        await WaitUntilAsync(() => model.Calls == 1);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(0, model.ToolRuns); // the speculative turn waits at its tool call

        // The user continues: the speculation is discarded and its tool never runs.
        await SpeakAsync(engine, 300);
        stt.Emit(new TranscriptionEvent.Partial("Send the email to Anna. Actually, to Bob instead."));
        await Task.Delay(30, TestContext.Current.CancellationToken);
        await SilenceAsync(engine, 700);
        var events = await CollectUntilAsync(engine, evt => evt is VoiceEngineEvent.ResponseDone);

        // The first speculation was discarded; the second (on the full request) was promoted.
        Assert.Single(events.OfType<VoiceEngineEvent.TurnStarted>());
        Assert.Equal(2, model.Calls);
        Assert.Equal(1, model.ToolRuns);
        Assert.Equal("Send the email to Anna. Actually, to Bob instead.", model.Inputs[^1]);
    }

    [Fact]
    public async Task Cascade_holds_playback_on_a_cough_and_interrupts_on_real_speech()
    {
        var stt = new FakeTranscriber();
        var model = new FakeTurnModel(string.Join(' ', Enumerable.Repeat("This is a long answer.", 12)));
        await using var engine = CreateEngine(stt, model, speculation: false);
        await engine.StartAsync(Context(), CancellationToken.None);

        await SpeakAsync(engine, 400);
        stt.Emit(new TranscriptionEvent.Partial("Tell me a story."));
        await Task.Delay(30, TestContext.Current.CancellationToken);
        await SilenceAsync(engine, 400);
        await CollectUntilAsync(engine, evt => evt is VoiceEngineEvent.AssistantAudio);

        await SpeakAsync(engine, 100); // a cough
        await SilenceAsync(engine, 200);
        var cough = await CollectUntilAsync(engine, evt => evt is VoiceEngineEvent.PlaybackResume);
        Assert.Contains(cough, evt => evt is VoiceEngineEvent.PlaybackHold);
        Assert.DoesNotContain(cough, evt => evt is VoiceEngineEvent.Interrupted);

        await SpeakAsync(engine, 300);
        var barge = await CollectUntilAsync(engine, evt => evt is VoiceEngineEvent.Interrupted);
        var interrupted = barge.OfType<VoiceEngineEvent.Interrupted>().Single();
        Assert.Equal(2, interrupted.NewEpoch);
        Assert.Contains(barge, evt => evt is VoiceEngineEvent.PlaybackHold);
    }

    [Fact]
    public async Task Cascade_turns_continue_the_conversation_history()
    {
        var stt = new FakeTranscriber();
        var model = new FakeTurnModel("Twelve degrees.");
        await using var engine = new CascadeVoiceEngine(stt, new FakeSynthesizer(), _ => model,
            _ => Task.FromResult<IReadOnlyList<ChatMessage>>([new ChatMessage(ChatRole.User, "I'm in Utrecht.")]),
            new CascadeOptions(Speculation: false, Backchannels: false), NullLogger.Instance);
        await engine.StartAsync(Context(), CancellationToken.None);

        await SpeakAsync(engine, 300);
        stt.Emit(new TranscriptionEvent.Final("How warm is it?"));
        await Task.Delay(30, TestContext.Current.CancellationToken);
        await SilenceAsync(engine, 450);
        await CollectUntilAsync(engine, evt => evt is VoiceEngineEvent.ResponseDone);

        Assert.Equal("I'm in Utrecht.", Assert.Single(model.Histories[0]).Text);
    }

    private static CascadeVoiceEngine CreateEngine(FakeTranscriber stt, FakeTurnModel model, bool speculation = true) =>
        new(stt, new FakeSynthesizer(), _ => model, _ => Task.FromResult<IReadOnlyList<ChatMessage>>([]),
            new CascadeOptions(speculation, Backchannels: false), NullLogger.Instance);

    private static VoiceEngineContext Context() =>
        new(Guid.NewGuid(), Guid.NewGuid(), "Be brief.", [], null);

    private static async Task SpeakAsync(IVoiceEngine engine, int ms)
    {
        for (var i = 0; i < ms / 20; i++) engine.PushMicrophone(Tone(6000), Now());
        await Task.Delay(20);
    }

    private static async Task SilenceAsync(IVoiceEngine engine, int ms)
    {
        // Frames arrive in real time so wall-clock based playback estimates stay consistent.
        for (var i = 0; i < ms / 20; i++)
        {
            engine.PushMicrophone(Noise(60), Now());
            await Task.Delay(20);
        }
    }

    private static List<VoiceEngineEvent> Drain(IVoiceEngine engine)
    {
        var events = new List<VoiceEngineEvent>();
        while (engine.Events.TryRead(out var evt)) events.Add(evt);
        return events;
    }

    private static async Task<List<VoiceEngineEvent>> CollectUntilAsync(IVoiceEngine engine,
        Func<VoiceEngineEvent, bool> stop)
    {
        var events = new List<VoiceEngineEvent>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var evt in engine.Events.ReadAllAsync(timeout.Token))
        {
            events.Add(evt);
            if (stop(evt)) return events;
        }
        return events;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 250 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }

    private static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() /
                                   (double)System.Diagnostics.Stopwatch.Frequency;

    private static short[] Tone(int amplitude, int samples = FrameSamples) =>
        Enumerable.Range(0, samples).Select(i => (short)(amplitude * Math.Sin(i * 2 * Math.PI * 220 / Rate))).ToArray();

    private static short[] Noise(int amplitude) =>
        Enumerable.Range(0, FrameSamples).Select(i => (short)(i % 2 == 0 ? amplitude : -amplitude)).ToArray();

    private static AudioFrame Frame(short marker)
    {
        var samples = Enumerable.Repeat(marker, Rate / 10).ToArray(); // 100 ms
        return new AudioFrame(VoicePcm.ToBytes(samples), Rate, 1, samples.Length);
    }

    private static short Marker(AudioFrame frame) => VoicePcm.ToInt16(frame.DataBytes)[0];

    private sealed class RecordingSink : IAudioSink
    {
        public List<AudioFrame> Played { get; } = [];
        public int Clears;

        public Task CaptureAsync(AudioFrame frame)
        {
            lock (Played) Played.Add(frame);
            return Task.CompletedTask;
        }

        public void ClearQueue() => Interlocked.Increment(ref Clears);
    }

    private sealed class FakeTranscriber : ISpeechTranscriber
    {
        private readonly Channel<TranscriptionEvent> _events = Channel.CreateUnbounded<TranscriptionEvent>();
        public string Provider => "fake";
        public string Model => "fake-stt";
        public bool SupportsStreaming => true;

        public void Emit(TranscriptionEvent evt) => _events.Writer.TryWrite(evt);

        public Task<SpeechTranscript> TranscribeAsync(byte[] audio, string mediaType, string? language,
            CancellationToken cancellationToken) => Task.FromResult(new SpeechTranscript("", null, null));

        public Task<IStreamingTranscription> OpenStreamAsync(int sampleRate, string? language,
            CancellationToken cancellationToken) => Task.FromResult<IStreamingTranscription>(new Stream(_events));

        private sealed class Stream(Channel<TranscriptionEvent> events) : IStreamingTranscription
        {
            public ValueTask SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken) =>
                ValueTask.CompletedTask;

            public ValueTask CommitAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

            public IAsyncEnumerable<TranscriptionEvent> ReadEventsAsync(CancellationToken cancellationToken) =>
                events.Reader.ReadAllAsync(cancellationToken);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>Returns 100 ms of tone for every text chunk it receives.</summary>
    private sealed class FakeSynthesizer : ISpeechSynthesizer
    {
        public string Provider => "fake";
        public string Model => "fake-tts";

        public Task<SynthesizedSpeech> SynthesizeAsync(SpeechSynthesisRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new SynthesizedSpeech(SpeechAudio.ToWav(SpeechAudio.ToBytes(Tone(2000, 2400)), Rate),
                SpeechAudioFormat.Wav));

        public Task<IStreamingSynthesis> OpenStreamAsync(string? voice, int sampleRate,
            CancellationToken cancellationToken) => Task.FromResult<IStreamingSynthesis>(new Stream());

        private sealed class Stream : IStreamingSynthesis
        {
            private readonly Channel<SpeechAudioChunk> _audio = Channel.CreateUnbounded<SpeechAudioChunk>();

            public ValueTask SendTextAsync(string delta, CancellationToken cancellationToken)
            {
                _audio.Writer.TryWrite(new SpeechAudioChunk(SpeechAudio.ToBytes(Tone(2000, 2400)), Rate));
                return ValueTask.CompletedTask;
            }

            public ValueTask CompleteAsync(CancellationToken cancellationToken)
            {
                _audio.Writer.TryComplete();
                return ValueTask.CompletedTask;
            }

            public ValueTask AbortAsync()
            {
                _audio.Writer.TryComplete();
                return ValueTask.CompletedTask;
            }

            public IAsyncEnumerable<SpeechAudioChunk> ReadAudioAsync(CancellationToken cancellationToken) =>
                _audio.Reader.ReadAllAsync(cancellationToken);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeTurnModel(string reply, bool callsTool = false) : IVoiceTurnModel
    {
        public int Calls;
        public int ToolRuns;
        public List<string> Inputs { get; } = [];
        public List<IReadOnlyList<ChatMessage>> Histories { get; } = [];

        public async IAsyncEnumerable<string> StreamReplyAsync(IReadOnlyList<ChatMessage> history, string userText,
            ToolGate gate, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            lock (Inputs)
            {
                Inputs.Add(userText);
                Histories.Add(history.ToArray());
            }
            if (callsTool)
            {
                await gate.WaitAsync(cancellationToken);
                Interlocked.Increment(ref ToolRuns);
            }
            foreach (var word in reply.Split(' '))
            {
                await Task.Delay(5, cancellationToken);
                yield return word + " ";
            }
        }
    }
}
