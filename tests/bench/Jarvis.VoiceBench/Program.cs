using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Jarvis.Agents.ModelProviders;
using Jarvis.Agents.Speech;
using Jarvis.Api.Realtime.Engines;
using Jarvis.Application.Models;
using Jarvis.Application.Speech;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

// Voice latency benchmark for the streaming (cascade) engine.
//
// It drives the real CascadeVoiceEngine with synthetic microphone audio in real time and measures, per turn:
//   perceived    end of speech → the engine's first response event ("heard you" cue, turn committed or audio)
//   response     end of speech → first reply audio frame
//   interruption first loud frame over a reply → playback hold
//
// Fake mode (default) injects provider latencies, so it measures Jarvis' own turn-taking, speculation and pipeline
// overhead and catches regressions. Real mode (--real) uses Vercel AI Gateway for the language model and text to
// speech (key in JARVIS_BENCH_AI_GATEWAY_KEY); transcription stays simulated because the benchmark has no human voice.
//
//   dotnet run --project tests/bench/Jarvis.VoiceBench -- [--real] [--turns 10] [--stt-ms 150] [--llm-ms 350]
//       [--tts-ms 120] [--model deepseek/deepseek-v4.1-flash] [--tts elevenlabs/eleven-flash-v2.5] [--voice id]
//       [--websockets]

var options = BenchOptions.Parse(args);
Console.WriteLine($"Jarvis voice benchmark — {(options.Real ? "real gateway" : "simulated providers")}, {options.Turns} turns each");
Console.WriteLine(options.Real
    ? $"model {options.Model}, tts {options.Tts} ({(options.WebSockets ? "WebSocket stream" : "sentence REST")}), stt simulated {options.SttMs} ms"
    : $"stt {options.SttMs} ms, llm first token {options.LlmMs} ms, tts first audio {options.TtsMs} ms");
Console.WriteLine();

var results = new List<(string Name, List<double> Values, double Target)>();
foreach (var speculation in new[] { true, false })
{
    var run = await Bench.RunAsync(options, speculation);
    var label = speculation ? "speculative" : "regular";
    results.Add(($"perceived ({label})", run.Perceived, 150));
    results.Add(($"response ({label})", run.Response, speculation ? 300 : 800));
    if (speculation) results.Add(("interruption", run.Interruption, 80));
}

Console.WriteLine($"{"metric",-26}{"n",4}{"p50 ms",10}{"p95 ms",10}{"target",9}  result");
var failed = false;
foreach (var (name, values, target) in results)
{
    var sorted = values.Order().ToArray();
    double? p50 = sorted.Length == 0 ? null : Percentile(sorted, 0.5);
    double? p95 = sorted.Length == 0 ? null : Percentile(sorted, 0.95);
    var meets = p50 <= target;
    failed |= !meets;
    Console.WriteLine($"{name,-26}{sorted.Length,4}{p50,10:F0}{p95,10:F0}{target,9:F0}  {(meets ? "meets" : "MISSES")}");
}
Console.WriteLine();
Console.WriteLine("Targets are engineering goals, not provider guarantees. Network and provider time is included in real mode.");
return failed && options.Strict ? 1 : 0;

static double Percentile(double[] sorted, double p)
{
    var rank = p * (sorted.Length - 1);
    var low = (int)Math.Floor(rank);
    var high = (int)Math.Ceiling(rank);
    return sorted[low] + (sorted[high] - sorted[low]) * (rank - low);
}

internal sealed record BenchOptions(bool Real, int Turns, int SttMs, int LlmMs, int TtsMs, string Model, string Tts,
    string? Voice, bool WebSockets, bool Strict, bool Verbose = false)
{
    public static BenchOptions Parse(string[] args)
    {
        string? Value(string name) => args.SkipWhile(arg => arg != name).Skip(1).FirstOrDefault();
        int Int(string name, int fallback) => int.TryParse(Value(name), out var value) ? value : fallback;
        return new BenchOptions(args.Contains("--real"), Int("--turns", 10), Int("--stt-ms", 150), Int("--llm-ms", 350),
            Int("--tts-ms", 120), Value("--model") ?? "deepseek/deepseek-v4.1-flash",
            Value("--tts") ?? "elevenlabs/eleven-flash-v2.5", Value("--voice") ?? "hpp4J3VqNfWAUOO0d1Us",
            args.Contains("--websockets"), args.Contains("--strict"), args.Contains("--verbose"));
    }
}

internal sealed class ConsoleLogger : Microsoft.Extensions.Logging.ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) =>
        logLevel >= Microsoft.Extensions.Logging.LogLevel.Information;

    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
        TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Console.Error.WriteLine($"{logLevel}: {formatter(state, exception)} {exception?.GetType().Name} {exception?.Message}");
}

internal static class Bench
{
    private const int Rate = 24_000;
    private const int Frame = Rate / 50;
    private static readonly string[] Requests =
    [
        "What's the weather tomorrow?", "Remind me to call Anna at five.", "How long is the drive to Utrecht?",
        "What's on my calendar this afternoon?", "Play something relaxing.", "Is it going to rain tonight?"
    ];

    public sealed record Run(List<double> Perceived, List<double> Response, List<double> Interruption);

    public static async Task<Run> RunAsync(BenchOptions options, bool speculation)
    {
        var stt = new ScriptedTranscriber(options.SttMs);
        var (synthesizer, model) = Providers(options);
        await using var engine = new CascadeVoiceEngine(stt, synthesizer, _ => model,
            _ => Task.FromResult<IReadOnlyList<ChatMessage>>([]),
            new CascadeOptions(speculation, Backchannels: false, Voice: options.Voice),
            options.Verbose ? new ConsoleLogger() : NullLogger.Instance);
        await engine.StartAsync(new VoiceEngineContext(Guid.NewGuid(), Guid.NewGuid(),
            "You are a concise voice assistant. Answer in one short sentence.", [], null), CancellationToken.None);
        var run = new Run([], [], []);
        var events = Channel.CreateUnbounded<(double At, VoiceEngineEvent Event)>();
        _ = Task.Run(async () =>
        {
            await foreach (var evt in engine.Events.ReadAllAsync())
            {
                if (evt is VoiceEngineEvent.Failed failed) Console.Error.WriteLine("engine: " + failed.Message);
                events.Writer.TryWrite((Now(), evt));
            }
        });

        for (var turn = 0; turn < options.Turns; turn++)
        {
            var request = Requests[turn % Requests.Length];
            while (events.Reader.TryRead(out _)) { }
            var speechEnd = await SpeakAsync(engine, stt, request, 1_200);
            double? perceived = null, response = null;
            var deadline = Now() + 15;
            var audioSeen = false;
            while (Now() < deadline && response is null)
            {
                engine.PushMicrophone(Quiet(), Now());
                await Task.Delay(20);
                while (events.Reader.TryRead(out var item))
                {
                    if (item.Event is VoiceEngineEvent.TurnStarted or VoiceEngineEvent.AssistantAudio
                        or VoiceEngineEvent.Considering { Active: true })
                        perceived ??= (item.At - speechEnd) * 1000;
                    if (item.Event is VoiceEngineEvent.AssistantAudio)
                    {
                        response ??= (item.At - speechEnd) * 1000;
                        audioSeen = true;
                    }
                }
            }
            if (perceived is { } p) run.Perceived.Add(p);
            if (response is { } r) run.Response.Add(r);

            if (speculation && audioSeen)
            {
                // Talk over the reply and time the playback hold from the first loud frame.
                var loudAt = Now();
                double? hold = null;
                for (var i = 0; i < 20 && hold is null; i++)
                {
                    engine.PushMicrophone(Loud(), Now());
                    await Task.Delay(20);
                    while (events.Reader.TryRead(out var item))
                        if (item.Event is VoiceEngineEvent.PlaybackHold) hold ??= (item.At - loudAt) * 1000;
                }
                if (hold is { } h) run.Interruption.Add(h);
            }
            for (var i = 0; i < 60; i++)
            {
                engine.PushMicrophone(Quiet(), Now());
                await Task.Delay(20);
            }
        }
        return run;
    }

    /// <summary>Speaks for the given time, publishing growing partials; returns when speech ended.</summary>
    private static async Task<double> SpeakAsync(CascadeVoiceEngine engine, ScriptedTranscriber stt, string text, int ms)
    {
        var words = text.Split(' ');
        var frames = ms / 20;
        for (var i = 0; i < frames; i++)
        {
            engine.PushMicrophone(Loud(), Now());
            var shown = (int)Math.Ceiling(words.Length * (i + 1) / (double)frames);
            if (i % 10 == 9 || i == frames - 1) stt.Publish(string.Join(' ', words.Take(shown)), i == frames - 1);
            await Task.Delay(20);
        }
        return Now();
    }

    private static (ISpeechSynthesizer, IVoiceTurnModel) Providers(BenchOptions options)
    {
        if (!options.Real)
            return (new SimulatedSynthesizer(options.TtsMs), new SimulatedModel(options.LlmMs));
        var key = Environment.GetEnvironmentVariable("JARVIS_BENCH_AI_GATEWAY_KEY")
                  ?? throw new InvalidOperationException("Set JARVIS_BENCH_AI_GATEWAY_KEY for --real.");
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        var endpoints = new ModelProviderEndpoints(configuration);
        var gateway = new GatewaySpeechSynthesizer(new HttpClient(), endpoints, key, options.Tts, options.Voice);
        ISpeechSynthesizer synthesizer = options.WebSockets ? gateway : new SentenceOnly(gateway);
        var chat = new OpenAiCompatibleClientFactory(configuration, NullLoggerFactory.Instance)
            .CreateChatClient(ModelProviderIds.Vercel, key, options.Model);
        return (synthesizer, new ChatModel(chat));
    }

    private static double Now() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private static short[] Loud() =>
        Enumerable.Range(0, Frame).Select(i => (short)(6000 * Math.Sin(i * 2 * Math.PI * 220 / Rate))).ToArray();

    private static short[] Quiet() =>
        Enumerable.Range(0, Frame).Select(i => (short)(i % 2 == 0 ? 50 : -50)).ToArray();

    private sealed class ScriptedTranscriber(int delayMs) : ISpeechTranscriber
    {
        private readonly Channel<TranscriptionEvent> _events = Channel.CreateUnbounded<TranscriptionEvent>();
        public string Provider => "simulated";
        public string Model => "stt";
        public bool SupportsStreaming => true;

        public void Publish(string text, bool final) => _ = Task.Run(async () =>
        {
            await Task.Delay(delayMs);
            _events.Writer.TryWrite(final ? new TranscriptionEvent.Final(text) : new TranscriptionEvent.Partial(text));
        });

        public Task<SpeechTranscript> TranscribeAsync(byte[] audio, string mediaType, string? language,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IStreamingTranscription> OpenStreamAsync(int sampleRate, string? language,
            CancellationToken cancellationToken) => Task.FromResult<IStreamingTranscription>(new Stream(_events));

        private sealed class Stream(Channel<TranscriptionEvent> events) : IStreamingTranscription
        {
            public ValueTask SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct) => ValueTask.CompletedTask;
            public ValueTask CommitAsync(CancellationToken ct) => ValueTask.CompletedTask;
            public IAsyncEnumerable<TranscriptionEvent> ReadEventsAsync(CancellationToken ct) => events.Reader.ReadAllAsync(ct);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class SimulatedModel(int firstTokenMs) : IVoiceTurnModel
    {
        public async IAsyncEnumerable<string> StreamReplyAsync(IReadOnlyList<ChatMessage> history, string userText,
            ToolGate gate, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Delay(firstTokenMs, cancellationToken);
            foreach (var word in "Sure, it will be sunny and around twelve degrees tomorrow.".Split(' '))
            {
                yield return word + " ";
                await Task.Delay(15, cancellationToken);
            }
        }
    }

    private sealed class ChatModel(IChatClient client) : IVoiceTurnModel
    {
        public async IAsyncEnumerable<string> StreamReplyAsync(IReadOnlyList<ChatMessage> history, string userText,
            ToolGate gate, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var update in client.GetStreamingResponseAsync(
                               [new ChatMessage(ChatRole.System, "Answer in one short spoken sentence."),
                                new ChatMessage(ChatRole.User, userText)],
                               new ChatOptions { MaxOutputTokens = 512 }, cancellationToken))
                if (!string.IsNullOrEmpty(update.Text)) yield return update.Text;
        }
    }

    private sealed class SimulatedSynthesizer(int firstAudioMs) : ISpeechSynthesizer
    {
        public string Provider => "simulated";
        public string Model => "tts";

        public Task<SynthesizedSpeech> SynthesizeAsync(SpeechSynthesisRequest request, CancellationToken ct) =>
            Task.FromResult(new SynthesizedSpeech(SpeechAudio.ToWav(new byte[4800], Rate), SpeechAudioFormat.Wav));

        public Task<IStreamingSynthesis> OpenStreamAsync(string? voice, int sampleRate, CancellationToken ct) =>
            Task.FromResult<IStreamingSynthesis>(new Stream(firstAudioMs));

        private sealed class Stream(int firstAudioMs) : IStreamingSynthesis
        {
            private readonly Channel<SpeechAudioChunk> _audio = Channel.CreateUnbounded<SpeechAudioChunk>();
            private bool _first = true;

            public ValueTask SendTextAsync(string delta, CancellationToken ct)
            {
                var wait = _first ? firstAudioMs : 0;
                _first = false;
                _ = Task.Delay(wait, ct).ContinueWith(_ =>
                    _audio.Writer.TryWrite(new SpeechAudioChunk(new byte[Rate / 5], Rate)), TaskScheduler.Default);
                return ValueTask.CompletedTask;
            }

            public ValueTask CompleteAsync(CancellationToken ct)
            {
                _ = Task.Delay(firstAudioMs + 50, ct).ContinueWith(_ => _audio.Writer.TryComplete(), TaskScheduler.Default);
                return ValueTask.CompletedTask;
            }

            public ValueTask AbortAsync()
            {
                _audio.Writer.TryComplete();
                return ValueTask.CompletedTask;
            }

            public IAsyncEnumerable<SpeechAudioChunk> ReadAudioAsync(CancellationToken ct) => _audio.Reader.ReadAllAsync(ct);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>Forces the sentence-by-sentence REST path, for environments without WebSocket access.</summary>
    private sealed class SentenceOnly(ISpeechSynthesizer inner) : ISpeechSynthesizer
    {
        public string Provider => inner.Provider;
        public string Model => inner.Model;

        public Task<SynthesizedSpeech> SynthesizeAsync(SpeechSynthesisRequest request, CancellationToken ct) =>
            inner.SynthesizeAsync(request, ct);

        public Task<IStreamingSynthesis> OpenStreamAsync(string? voice, int sampleRate, CancellationToken ct) =>
            Task.FromResult<IStreamingSynthesis>(new SentenceSynthesisStream(inner, voice, sampleRate));
    }
}
