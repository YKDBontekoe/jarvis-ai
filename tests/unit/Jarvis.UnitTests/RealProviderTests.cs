using System.Diagnostics;
using Jarvis.Agents.ModelProviders;
using Jarvis.Agents.ModelProviders.Catalog;
using Jarvis.Agents.Speech;
using Jarvis.Application.Models;
using Jarvis.Application.Speech;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jarvis.UnitTests;

/// <summary>
/// Calls the real Vercel AI Gateway. Skipped unless <c>JARVIS_TEST_AI_GATEWAY_KEY</c> is set; the WebSocket tests
/// also need <c>JARVIS_TEST_WEBSOCKETS=1</c> (some sandboxes proxy HTTPS but not WebSocket upgrades). Optional:
/// <c>JARVIS_TEST_CHAT_MODEL</c>, <c>JARVIS_TEST_TTS_MODEL</c>, <c>JARVIS_TEST_STT_MODEL</c>,
/// <c>JARVIS_TEST_STREAMING_STT_MODEL</c>, <c>JARVIS_TEST_VOICE</c>. Latencies are written to the test output.
/// </summary>
[Trait("Category", "RealProvider")]
public sealed class RealProviderTests(ITestOutputHelper output)
{
    private static readonly string? Key = Environment.GetEnvironmentVariable("JARVIS_TEST_AI_GATEWAY_KEY");
    private static readonly bool WebSockets = Environment.GetEnvironmentVariable("JARVIS_TEST_WEBSOCKETS") == "1";
    private static string Env(string name, string fallback) => Environment.GetEnvironmentVariable(name) ?? fallback;

    private static readonly ModelProviderEndpoints Endpoints = new(new ConfigurationBuilder().Build());
    private static string ChatModel => Env("JARVIS_TEST_CHAT_MODEL", "openai/gpt-5-mini");
    private static string TtsModel => Env("JARVIS_TEST_TTS_MODEL", "elevenlabs/eleven-flash-v2.5");
    private static string SttModel => Env("JARVIS_TEST_STT_MODEL", "elevenlabs/scribe-v2");
    private static string StreamingSttModel => Env("JARVIS_TEST_STREAMING_STT_MODEL", "elevenlabs/scribe-v2-realtime");
    private static string Voice => Env("JARVIS_TEST_VOICE", "hpp4J3VqNfWAUOO0d1Us");

    [Fact]
    public async Task Live_catalog_lists_models_for_every_slot()
    {
        if (Key is null) Assert.Skip("Set JARVIS_TEST_AI_GATEWAY_KEY to run real-provider tests.");
        var catalog = new ModelCatalogService([new VercelGatewayCatalogSource(new HttpClient(), Endpoints)],
            new ProviderHealthMonitor(), NullLogger<ModelCatalogService>.Instance);
        foreach (var slot in ModelSlots.All)
        {
            var listing = await catalog.QueryAsync(new CatalogQuery(slot), _ => Task.FromResult<string?>(null),
                TestContext.Current.CancellationToken);
            output.WriteLine($"{slot}: {listing.Total} models");
            Assert.NotEmpty(listing.Models);
            Assert.All(listing.Models, model => Assert.True(model.Serves(slot)));
        }
    }

    [Fact]
    public async Task Chat_streams_through_the_openai_compatible_route()
    {
        if (Key is null) Assert.Skip("Set JARVIS_TEST_AI_GATEWAY_KEY to run real-provider tests.");
        var factory = new OpenAiCompatibleClientFactory(new ConfigurationBuilder().Build(), NullLoggerFactory.Instance);
        var client = factory.CreateChatClient(ModelProviderIds.Vercel, Key, ChatModel);
        var test = await ModelConnectionTester.TestChatAsync(client, ModelProviderIds.Vercel, ChatModel,
            TestContext.Current.CancellationToken);
        output.WriteLine($"{ChatModel}: first token {test.FirstByteMs} ms, total {test.LatencyMs} ms, error {test.Error}");
        Assert.True(test.Ok, test.Error);
    }

    [Fact]
    public async Task Speech_round_trips_through_text_to_speech_and_transcription()
    {
        if (Key is null) Assert.Skip("Set JARVIS_TEST_AI_GATEWAY_KEY to run real-provider tests.");
        var http = new HttpClient();
        var synthesizer = new GatewaySpeechSynthesizer(http, Endpoints, Key, TtsModel, Voice);
        var started = Stopwatch.GetTimestamp();
        var clip = await synthesizer.SynthesizeAsync(new SpeechSynthesisRequest(
            "Hello, this is Jarvis. How can I help you today?", null, SpeechAudioFormat.Wav),
            TestContext.Current.CancellationToken);
        output.WriteLine($"{TtsModel}: {clip.Audio.Length} bytes in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");

        var transcriber = new GatewaySpeechTranscriber(http, Endpoints, Key, SttModel, false);
        started = Stopwatch.GetTimestamp();
        var transcript = await transcriber.TranscribeAsync(clip.Audio, "audio/wav", null,
            TestContext.Current.CancellationToken);
        output.WriteLine($"{SttModel}: '{transcript.Text}' in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");
        Assert.Contains("Jarvis", transcript.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Streaming_speech_produces_audio_quickly()
    {
        if (Key is null || !WebSockets) Assert.Skip("Set JARVIS_TEST_AI_GATEWAY_KEY and JARVIS_TEST_WEBSOCKETS=1.");
        var synthesizer = new GatewaySpeechSynthesizer(new HttpClient(), Endpoints, Key, TtsModel, Voice);
        var opened = Stopwatch.GetTimestamp();
        await using var stream = await synthesizer.OpenStreamAsync(null, 24_000, TestContext.Current.CancellationToken);
        var connectMs = Stopwatch.GetElapsedTime(opened).TotalMilliseconds;
        var sent = Stopwatch.GetTimestamp();
        await stream.SendTextAsync("Sure, here is the forecast for tomorrow. ", TestContext.Current.CancellationToken);
        await stream.CompleteAsync(TestContext.Current.CancellationToken);
        double? first = null;
        var bytes = 0;
        await foreach (var chunk in stream.ReadAudioAsync(TestContext.Current.CancellationToken))
        {
            first ??= Stopwatch.GetElapsedTime(sent).TotalMilliseconds;
            bytes += chunk.Pcm.Length;
        }
        output.WriteLine($"{TtsModel} stream: connect {connectMs:F0} ms, first audio {first:F0} ms, {bytes} bytes");
        Assert.True(bytes > 0);
    }

    [Fact]
    public async Task Streaming_transcription_returns_partials_and_a_final()
    {
        if (Key is null || !WebSockets) Assert.Skip("Set JARVIS_TEST_AI_GATEWAY_KEY and JARVIS_TEST_WEBSOCKETS=1.");
        var http = new HttpClient();
        var clip = await new GatewaySpeechSynthesizer(http, Endpoints, Key, TtsModel, Voice).SynthesizeAsync(
            new SpeechSynthesisRequest("What's the weather tomorrow in Utrecht?", null, SpeechAudioFormat.Wav),
            TestContext.Current.CancellationToken);
        var wav = SpeechAudio.FromWav(clip.Audio) ?? throw new InvalidOperationException("Expected WAV audio.");
        var pcm = SpeechAudio.ToBytes(SpeechAudio.Resample(SpeechAudio.ToSamples(wav.Pcm), wav.SampleRate, 16_000));

        var transcriber = new GatewaySpeechTranscriber(http, Endpoints, Key, StreamingSttModel, true);
        await using var stream = await transcriber.OpenStreamAsync(16_000, null, TestContext.Current.CancellationToken);
        var started = Stopwatch.GetTimestamp();
        _ = Task.Run(async () =>
        {
            for (var offset = 0; offset < pcm.Length; offset += 3200)
            {
                await stream.SendAudioAsync(pcm.AsMemory(offset, Math.Min(3200, pcm.Length - offset)), CancellationToken.None);
                await Task.Delay(100);
            }
            for (var i = 0; i < 15; i++)
            {
                await stream.SendAudioAsync(new byte[3200], CancellationToken.None);
                await Task.Delay(100);
            }
        });
        double? firstPartial = null;
        string? final = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        await foreach (var evt in stream.ReadEventsAsync(timeout.Token))
        {
            if (evt is TranscriptionEvent.Partial) firstPartial ??= Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (evt is TranscriptionEvent.Final { Text.Length: > 0 } done) { final = done.Text; break; }
        }
        output.WriteLine($"{StreamingSttModel}: first partial {firstPartial:F0} ms, final '{final}'");
        Assert.Contains("weather", final, StringComparison.OrdinalIgnoreCase);
    }
}
