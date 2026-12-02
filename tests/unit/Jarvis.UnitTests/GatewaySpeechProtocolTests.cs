using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Jarvis.Agents.ModelProviders;
using Jarvis.Agents.Speech;
using Jarvis.Application.Speech;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Jarvis.UnitTests;

/// <summary>
/// Runs the gateway speech, transcription and realtime clients against an in-process server that speaks the AI
/// Gateway envelopes (as implemented by <c>@ai-sdk/gateway</c> and <c>@ai-sdk/provider-utils</c>), checking
/// routes, headers, subprotocols and frame shapes.
/// </summary>
public sealed class GatewaySpeechProtocolTests : IAsyncLifetime
{
    private WebApplication? _app;
    private ModelProviderEndpoints _endpoints = null!;
    private readonly List<string> _log = [];

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.UseWebSockets();
        _app.Map("/v4/ai/speech-model", SpeechAsync);
        _app.Map("/v4/ai/transcription-model", TranscriptionAsync);
        _app.Map("/v4/ai/realtime-model", RealtimeAsync);
        await _app.StartAsync();
        var address = _app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>()
            .Addresses.First();
        _endpoints = new ModelProviderEndpoints(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AiGateway:BaseUrl"] = address }).Build());
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }

    [Fact]
    public async Task Batch_speech_and_transcription_use_the_gateway_v4_routes_and_headers()
    {
        var handler = new RecordingHandler();
        var http = new HttpClient(handler);
        var synthesizer = new GatewaySpeechSynthesizer(http, _endpoints, "test-key", "elevenlabs/eleven-flash-v2.5",
            "hpp4J3VqNfWAUOO0d1Us");
        handler.Respond = """{"audio":"AQID","warnings":[]}""";

        var clip = await synthesizer.SynthesizeAsync(new SpeechSynthesisRequest("Hello", null, SpeechAudioFormat.Mp3),
            CancellationToken.None);

        Assert.Equal([1, 2, 3], clip.Audio);
        Assert.EndsWith("/v4/ai/speech-model", handler.Uri!.AbsolutePath);
        Assert.Equal("Bearer test-key", handler.Headers["Authorization"]);
        Assert.Equal("elevenlabs/eleven-flash-v2.5", handler.Headers["ai-model-id"]);
        Assert.Equal("4", handler.Headers["ai-speech-model-specification-version"]);
        Assert.Equal("0.0.1", handler.Headers["ai-gateway-protocol-version"]);
        using (var body = JsonDocument.Parse(handler.Body!))
        {
            Assert.Equal("Hello", body.RootElement.GetProperty("text").GetString());
            Assert.Equal("hpp4J3VqNfWAUOO0d1Us", body.RootElement.GetProperty("voice").GetString());
            Assert.Equal("mp3", body.RootElement.GetProperty("outputFormat").GetString());
        }

        handler.Respond = """{"text":"Hello there","language":"eng","durationInSeconds":1.5,"segments":[]}""";
        var transcriber = new GatewaySpeechTranscriber(http, _endpoints, "test-key", "elevenlabs/scribe-v2", false);
        var transcript = await transcriber.TranscribeAsync([9, 9], "audio/wav", null, CancellationToken.None);
        Assert.Equal("Hello there", transcript.Text);
        Assert.Equal(1.5, transcript.DurationSeconds);
        Assert.EndsWith("/v4/ai/transcription-model", handler.Uri!.AbsolutePath);
        Assert.Equal("4", handler.Headers["ai-transcription-model-specification-version"]);

        handler.Status = System.Net.HttpStatusCode.Forbidden;
        handler.Respond = """{"error":{"message":"Free tier users do not have access to this model.","type":"no_providers_available"}}""";
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => transcriber.TranscribeAsync([1], "audio/wav",
            null, CancellationToken.None));
        Assert.Contains("Free tier", error.Message);
    }

    [Fact]
    public async Task Streaming_speech_sends_the_envelope_and_returns_pcm()
    {
        var synthesizer = new GatewaySpeechSynthesizer(new HttpClient(), _endpoints, "test-key",
            "elevenlabs/eleven-flash-v2.5", "hpp4J3VqNfWAUOO0d1Us");
        await using var stream = await synthesizer.OpenStreamAsync(null, 24_000, CancellationToken.None);
        await stream.SendTextAsync("Hello ", CancellationToken.None);
        await stream.SendTextAsync("there.", CancellationToken.None);
        await stream.CompleteAsync(CancellationToken.None);

        var chunks = new List<SpeechAudioChunk>();
        await foreach (var chunk in stream.ReadAudioAsync(CancellationToken.None)) chunks.Add(chunk);

        Assert.Equal(2, chunks.Count);
        Assert.All(chunks, chunk => Assert.Equal(24_000, chunk.SampleRate));
        lock (_log)
        {
            Assert.Contains("speech start voice=hpp4J3VqNfWAUOO0d1Us format=audio/pcm@24000 model=elevenlabs/eleven-flash-v2.5 auth=Bearer test-key protocol=ai-gateway-speech.v1", _log);
            Assert.Contains("speech text=Hello there.", _log);
        }
    }

    [Fact]
    public async Task Streaming_transcription_sends_binary_pcm_and_reads_partials_and_finals()
    {
        var transcriber = new GatewaySpeechTranscriber(new HttpClient(), _endpoints, "test-key",
            "elevenlabs/scribe-v2-realtime", true);
        await using var stream = await transcriber.OpenStreamAsync(16_000, null, CancellationToken.None);
        await stream.SendAudioAsync(new byte[3200], CancellationToken.None);
        await stream.SendAudioAsync(new byte[3200], CancellationToken.None);

        var events = new List<TranscriptionEvent>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var evt in stream.ReadEventsAsync(timeout.Token))
        {
            events.Add(evt);
            if (evt is TranscriptionEvent.Final) break;
        }

        Assert.Equal(new TranscriptionEvent.Partial("What's the"), events[0]);
        Assert.Equal(new TranscriptionEvent.Partial("What's the weather"), events[1]);
        Assert.Equal(new TranscriptionEvent.Final("What's the weather?"), events[2]);
        lock (_log) Assert.Contains("transcription start format=audio/pcm@16000 protocol=ai-gateway-transcription.v1", _log);
    }

    [Fact]
    public async Task Realtime_sessions_configure_tools_stream_audio_and_return_tool_results()
    {
        var provider = new GatewayRealtimeProvider(_endpoints, "test-key", "openai/gpt-realtime-2");
        await using var connection = await provider.ConnectAsync(CancellationToken.None);
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{"title":{"type":"string"}}}""");
        await connection.ConfigureAsync(new RealtimeSessionConfig("Be brief.", "alloy",
            [new RealtimeTool("add_reminder", "Adds a reminder", schema.RootElement.Clone())], 24_000, "semantic-vad"),
            CancellationToken.None);
        await connection.AppendAudioAsync(new byte[4800], CancellationToken.None);

        var events = new List<RealtimeEvent>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var evt in connection.ReadEventsAsync(timeout.Token))
        {
            events.Add(evt);
            if (evt.Type == RealtimeEventTypes.FunctionCall)
                await connection.SendToolResultAsync(evt.CallId!, evt.Name!, "{\"ok\":true}", CancellationToken.None);
            if (evt.Type == RealtimeEventTypes.ResponseDone) break;
        }

        Assert.Equal(["session-created", "speech-started", "audio-delta", "function-call-arguments-done", "response-done"],
            events.Select(evt => evt.Type));
        Assert.Equal("add_reminder", events[3].Name);
        lock (_log)
        {
            Assert.Contains("realtime session voice=alloy tools=add_reminder turn=semantic-vad model=openai/gpt-realtime-2", _log);
            Assert.Contains("realtime tool-result call-1 {\"ok\":true}", _log);
        }
    }

    private void Log(string line)
    {
        lock (_log) _log.Add(line);
    }

    private async Task SpeechAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 426; return; }
        var protocol = context.WebSockets.WebSocketRequestedProtocols.FirstOrDefault();
        using var socket = await context.WebSockets.AcceptWebSocketAsync(protocol);
        var text = new StringBuilder();
        while (await ReceiveTextAsync(socket) is { } message)
        {
            using var frame = JsonDocument.Parse(message);
            var root = frame.RootElement;
            switch (root.GetProperty("type").GetString())
            {
                case "speech-stream.start":
                    var format = root.GetProperty("outputFormat");
                    Log($"speech start voice={root.GetProperty("voice").GetString()} " +
                        $"format={format.GetProperty("type").GetString()}@{format.GetProperty("rate").GetInt32()} " +
                        $"model={context.Request.Query["ai-model-id"]} auth={context.Request.Headers.Authorization} " +
                        $"protocol={protocol}");
                    break;
                case "speech-stream.text-delta":
                    text.Append(root.GetProperty("delta").GetString());
                    await SendAsync(socket, new { type = "audio", audio = Convert.ToBase64String(new byte[480]),
                        audioFormat = new { type = "audio/pcm", rate = 24000 } });
                    break;
                case "speech-stream.text-done":
                    Log("speech text=" + text);
                    await SendAsync(socket, new { type = "finish", usage = new { inputCharacters = text.Length } });
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    return;
            }
        }
    }

    private async Task TranscriptionAsync(HttpContext context)
    {
        var protocol = context.WebSockets.WebSocketRequestedProtocols.FirstOrDefault();
        using var socket = await context.WebSockets.AcceptWebSocketAsync(protocol);
        var buffer = new byte[64 * 1024];
        var audio = 0;
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
            if (result.MessageType == WebSocketMessageType.Close) return;
            if (result.MessageType == WebSocketMessageType.Text)
            {
                using var frame = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
                var format = frame.RootElement.GetProperty("inputAudioFormat");
                Log($"transcription start format={format.GetProperty("type").GetString()}@{format.GetProperty("rate").GetInt32()} protocol={protocol}");
                continue;
            }
            audio += result.Count;
            if (audio < 6400) continue;
            await SendAsync(socket, new { type = "transcript-partial", text = "What's the" });
            await SendAsync(socket, new { type = "transcript-delta", delta = "What's the weather" });
            await SendAsync(socket, new { type = "transcript-final", text = "What's the weather?" });
            await SendAsync(socket, new { type = "finish", text = "What's the weather?", segments = Array.Empty<object>() });
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            return;
        }
    }

    private async Task RealtimeAsync(HttpContext context)
    {
        var protocol = context.WebSockets.WebSocketRequestedProtocols.FirstOrDefault();
        using var socket = await context.WebSockets.AcceptWebSocketAsync(protocol);
        while (await ReceiveTextAsync(socket) is { } message)
        {
            using var frame = JsonDocument.Parse(message);
            var root = frame.RootElement;
            switch (root.GetProperty("type").GetString())
            {
                case "session-update":
                    var config = root.GetProperty("config");
                    Log($"realtime session voice={config.GetProperty("voice").GetString()} " +
                        $"tools={string.Join(',', config.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()))} " +
                        $"turn={config.GetProperty("turnDetection").GetProperty("type").GetString()} " +
                        $"model={context.Request.Query["ai-model-id"]}");
                    await SendAsync(socket, new { type = "session-created", sessionId = "s1" });
                    break;
                case "input-audio-append":
                    await SendAsync(socket, new { type = "speech-started", itemId = "u1" });
                    await SendAsync(socket, new { type = "audio-delta", responseId = "r1", itemId = "a1",
                        delta = Convert.ToBase64String(new byte[960]) });
                    await SendAsync(socket, new { type = "function-call-arguments-done", responseId = "r1",
                        itemId = "f1", callId = "call-1", name = "add_reminder", arguments = "{\"title\":\"x\"}" });
                    break;
                case "conversation-item-create":
                    var item = root.GetProperty("item");
                    Log($"realtime tool-result {item.GetProperty("callId").GetString()} {item.GetProperty("output").GetString()}");
                    await SendAsync(socket, new { type = "response-done", responseId = "r1", status = "completed" });
                    break;
            }
        }
    }

    private static async Task<string?> ReceiveTextAsync(WebSocket socket)
    {
        var buffer = new byte[64 * 1024];
        var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
        return result.MessageType == WebSocketMessageType.Close ? null : Encoding.UTF8.GetString(buffer, 0, result.Count);
    }

    private static Task SendAsync(WebSocket socket, object payload) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(payload), WebSocketMessageType.Text, true,
            CancellationToken.None);

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public string Respond { get; set; } = "{}";
        public System.Net.HttpStatusCode Status { get; set; } = System.Net.HttpStatusCode.OK;
        public Uri? Uri { get; private set; }
        public string? Body { get; private set; }
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Uri = request.RequestUri;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            foreach (var header in request.Headers) Headers[header.Key] = string.Join(",", header.Value);
            return new HttpResponseMessage(Status) { Content = new StringContent(Respond) };
        }
    }
}
