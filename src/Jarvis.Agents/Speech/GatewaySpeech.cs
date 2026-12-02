using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Jarvis.Agents.ModelProviders;
using Jarvis.Application.Models;
using Jarvis.Application.Speech;

namespace Jarvis.Agents.Speech;

/// <summary>
/// Vercel AI Gateway's audio routes (AI SDK specification v4, protocol 0.0.1), verified against the gateway and the
/// <c>@ai-sdk/gateway</c> client:
/// <list type="bullet">
/// <item>REST <c>POST /v4/ai/speech-model</c> and <c>/v4/ai/transcription-model</c>, model in <c>ai-model-id</c>.</item>
/// <item>WebSocket <c>/v4/ai/{speech|transcription|realtime}-model?ai-model-id=…</c> with a marker subprotocol
/// (<c>ai-gateway-speech.v1</c>, …) and the bearer key as a header (server-side clients can set headers).</item>
/// </list>
/// </summary>
internal static class GatewayProtocol
{
    public const string Version = "0.0.1";
    public const string SpeechSubprotocol = "ai-gateway-speech.v1";
    public const string TranscriptionSubprotocol = "ai-gateway-transcription.v1";
    public const string RealtimeSubprotocol = "ai-gateway-realtime.v1";
    public const int MaxFrameBytes = 64 * 1024;

    public static Dictionary<string, string> Headers(string apiKey, string? specification, string model)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = "Bearer " + apiKey,
            ["ai-gateway-protocol-version"] = Version,
            ["ai-model-id"] = model
        };
        if (specification is not null) headers[specification] = "4";
        return headers;
    }

    public static Uri Socket(ModelProviderEndpoints endpoints, string route, string model) =>
        new(ModelProviderEndpoints.ToWebSocket(new Uri(endpoints.VercelAi, route)) + "?ai-model-id=" +
            Uri.EscapeDataString(model));

    /// <summary>Reads a gateway error part or HTTP error body into a short message.</summary>
    public static string ErrorMessage(JsonElement root)
    {
        var error = root.TryGetProperty("error", out var e) ? e : root;
        if (error.ValueKind == JsonValueKind.String) return error.GetString() ?? "unknown error";
        return error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message) &&
               message.ValueKind == JsonValueKind.String
            ? message.GetString() ?? "unknown error"
            : "unknown error";
    }

    public static async Task<JsonDocument> PostAsync(HttpClient http, Uri uri, IReadOnlyDictionary<string, string> headers,
        object body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = JsonContent.Create(body, options: SpeechJson.Options)
        };
        foreach (var (name, value) in headers)
            if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                request.Headers.Authorization = AuthenticationHeaderValue.Parse(value);
            else request.Headers.TryAddWithoutValidation(name, value);
        using var response = await http.SendAsync(request, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        JsonDocument document;
        try { document = JsonDocument.Parse(text); }
        catch (JsonException)
        {
            throw new HttpRequestException($"The gateway answered {(int)response.StatusCode} without JSON.", null,
                response.StatusCode);
        }
        if (response.IsSuccessStatusCode) return document;
        using (document)
            throw new HttpRequestException(ErrorMessage(document.RootElement), null, response.StatusCode);
    }
}

public sealed class GatewaySpeechSynthesizer(HttpClient http, ModelProviderEndpoints endpoints, string apiKey,
    string model, string? defaultVoice) : ISpeechSynthesizer
{
    private const string Specification = "ai-speech-model-specification-version";

    public string Provider => ModelProviderIds.Vercel;
    public string Model => model;

    public async Task<SynthesizedSpeech> SynthesizeAsync(SpeechSynthesisRequest request,
        CancellationToken cancellationToken)
    {
        var format = request.Format.IsPcm ? "pcm" : request.Format.MediaType == "audio/wav" ? "wav" : "mp3";
        using var document = await GatewayProtocol.PostAsync(http, new Uri(endpoints.VercelAi, "speech-model"),
            GatewayProtocol.Headers(apiKey, Specification, model),
            new { text = request.Text, voice = request.Voice ?? defaultVoice, outputFormat = format,
                language = request.Language, speed = request.Speed }, cancellationToken);
        var audio = Convert.FromBase64String(document.RootElement.GetProperty("audio").GetString() ?? "");
        return new SynthesizedSpeech(audio, request.Format);
    }

    /// <summary>One gateway speech session per reply; callers that need a ready socket keep one warm themselves.</summary>
    public Task<IStreamingSynthesis> OpenStreamAsync(string? voice, int sampleRate,
        CancellationToken cancellationToken) =>
        OpenNewAsync(voice ?? defaultVoice, sampleRate, cancellationToken);

    private async Task<IStreamingSynthesis> OpenNewAsync(string? voice, int sampleRate,
        CancellationToken cancellationToken)
    {
        var socket = await SpeechSocket.ConnectAsync(GatewayProtocol.Socket(endpoints, "speech-model", model),
            GatewayProtocol.Headers(apiKey, Specification, model), [GatewayProtocol.SpeechSubprotocol],
            cancellationToken);
        // The start frame goes out at once so the gateway can open its upstream connection before text arrives.
        await socket.SendJsonAsync(new
        {
            type = "speech-stream.start",
            voice,
            outputFormat = new { type = "audio/pcm", rate = sampleRate }
        }, cancellationToken);
        return new GatewaySynthesisStream(socket, sampleRate);
    }

    private sealed class GatewaySynthesisStream(SpeechSocket socket, int sampleRate) : IStreamingSynthesis
    {
        private bool _done;

        public async ValueTask SendTextAsync(string delta, CancellationToken cancellationToken)
        {
            if (_done || delta.Length == 0) return;
            // Keep each text frame well under the gateway's 64 KiB limit.
            for (var offset = 0; offset < delta.Length; offset += 8 * 1024)
                await socket.SendJsonAsync(new
                {
                    type = "speech-stream.text-delta",
                    delta = delta.Substring(offset, Math.Min(8 * 1024, delta.Length - offset))
                }, cancellationToken);
        }

        public async ValueTask CompleteAsync(CancellationToken cancellationToken)
        {
            if (_done) return;
            _done = true;
            await socket.SendJsonAsync(new { type = "speech-stream.text-done" }, cancellationToken);
        }

        public async ValueTask AbortAsync()
        {
            _done = true;
            await socket.CloseAsync();
        }

        public async IAsyncEnumerable<SpeechAudioChunk> ReadAudioAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var message in socket.ReadAllAsync(cancellationToken))
            {
                if (!message.IsText) continue;
                using var part = JsonDocument.Parse(message.Data);
                var root = part.RootElement;
                var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (type == "audio" && root.TryGetProperty("audio", out var audio))
                {
                    var rate = root.TryGetProperty("audioFormat", out var format) &&
                               format.TryGetProperty("rate", out var r) && r.TryGetInt32(out var parsed)
                        ? parsed
                        : sampleRate;
                    yield return new SpeechAudioChunk(Convert.FromBase64String(audio.GetString() ?? ""), rate);
                }
                else if (type == "finish") yield break;
                else if (type == "error")
                    throw new HttpRequestException("Speech stream failed: " + GatewayProtocol.ErrorMessage(root));
            }
            if (!_done) yield break;
        }

        public ValueTask DisposeAsync() => socket.DisposeAsync();
    }

}

public sealed class GatewaySpeechTranscriber(HttpClient http, ModelProviderEndpoints endpoints, string apiKey,
    string model, bool streaming) : ISpeechTranscriber
{
    private const string Specification = "ai-transcription-model-specification-version";

    public string Provider => ModelProviderIds.Vercel;
    public string Model => model;
    public bool SupportsStreaming => streaming;

    public async Task<SpeechTranscript> TranscribeAsync(byte[] audio, string mediaType, string? language,
        CancellationToken cancellationToken)
    {
        using var document = await GatewayProtocol.PostAsync(http, new Uri(endpoints.VercelAi, "transcription-model"),
            GatewayProtocol.Headers(apiKey, Specification, model),
            new { audio = Convert.ToBase64String(audio), mediaType }, cancellationToken);
        var root = document.RootElement;
        return new SpeechTranscript(root.TryGetProperty("text", out var text) ? text.GetString() ?? "" : "",
            root.TryGetProperty("language", out var lang) && lang.ValueKind == JsonValueKind.String ? lang.GetString() : null,
            root.TryGetProperty("durationInSeconds", out var duration) && duration.TryGetDouble(out var seconds)
                ? seconds
                : null);
    }

    public async Task<IStreamingTranscription> OpenStreamAsync(int sampleRate, string? language,
        CancellationToken cancellationToken)
    {
        var socket = await SpeechSocket.ConnectAsync(GatewayProtocol.Socket(endpoints, "transcription-model", model),
            GatewayProtocol.Headers(apiKey, Specification, model), [GatewayProtocol.TranscriptionSubprotocol],
            cancellationToken);
        await socket.SendJsonAsync(new
        {
            type = "transcription-stream.start",
            inputAudioFormat = new { type = "audio/pcm", rate = sampleRate }
        }, cancellationToken);
        return new GatewayTranscriptionStream(socket);
    }

    private sealed class GatewayTranscriptionStream(SpeechSocket socket) : IStreamingTranscription
    {
        public async ValueTask SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken)
        {
            for (var offset = 0; offset < pcm.Length; offset += GatewayProtocol.MaxFrameBytes)
                await socket.SendBinaryAsync(pcm.Slice(offset, Math.Min(GatewayProtocol.MaxFrameBytes, pcm.Length - offset)),
                    cancellationToken);
        }

        /// <summary>The gateway envelope has no manual commit; the provider's own endpointing finalizes segments.</summary>
        public ValueTask CommitAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public async IAsyncEnumerable<TranscriptionEvent> ReadEventsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var partial = new System.Text.StringBuilder();
            await foreach (var message in socket.ReadAllAsync(cancellationToken))
            {
                if (!message.IsText) continue;
                TranscriptionEvent? next = null;
                using (var part = JsonDocument.Parse(message.Data))
                {
                    var root = part.RootElement;
                    switch (root.TryGetProperty("type", out var t) ? t.GetString() : null)
                    {
                        case "transcript-delta" when root.TryGetProperty("delta", out var delta):
                            partial.Append(delta.GetString());
                            next = new TranscriptionEvent.Partial(partial.ToString());
                            break;
                        case "transcript-partial" when root.TryGetProperty("text", out var text):
                            next = new TranscriptionEvent.Partial(text.GetString() ?? "");
                            break;
                        case "transcript-final" when root.TryGetProperty("text", out var text):
                            partial.Clear();
                            next = new TranscriptionEvent.Final(text.GetString() ?? "");
                            break;
                        case "error":
                            next = new TranscriptionEvent.Failed(GatewayProtocol.ErrorMessage(root));
                            break;
                        case "finish":
                            yield break;
                    }
                }
                if (next is not null) yield return next;
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (socket.IsOpen)
                    await socket.SendJsonAsync(new { type = "transcription-stream.audio-done" }, CancellationToken.None);
            }
            catch (Exception) { /* closing anyway */ }
            await socket.DisposeAsync();
        }
    }
}

/// <summary>
/// Keeps one connection opened ahead of time per key, so the next reply starts on a socket that has already
/// finished its TLS and WebSocket handshakes. Idle warm connections are replaced after a short time because
/// providers close idle sessions.
/// </summary>
public sealed class WarmPool<T> : IAsyncDisposable where T : class, IAsyncDisposable
{
    private static readonly TimeSpan MaxIdle = TimeSpan.FromSeconds(15);
    private readonly object _gate = new();
    private readonly Dictionary<string, (Task<T> Task, DateTimeOffset At)> _ready = [];
    private bool _disposed;

    public async Task<T> TakeAsync(string key, Func<CancellationToken, Task<T>> open,
        CancellationToken cancellationToken)
    {
        Task<T>? candidate = null;
        lock (_gate)
            if (_ready.Remove(key, out var warm) && DateTimeOffset.UtcNow - warm.At < MaxIdle)
                candidate = warm.Task;
        T? taken = null;
        if (candidate is not null)
        {
            try { taken = await candidate.WaitAsync(cancellationToken); }
            catch (Exception exception) when (exception is not OperationCanceledException) { taken = null; }
        }
        taken ??= await open(cancellationToken);
        Warm(key, open);
        return taken;
    }

    /// <summary>Opens the next connection in the background.</summary>
    public void Warm(string key, Func<CancellationToken, Task<T>> open)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_ready.TryGetValue(key, out var existing) && DateTimeOffset.UtcNow - existing.At < MaxIdle) return;
            var task = open(CancellationToken.None);
            _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ready[key] = (task, DateTimeOffset.UtcNow);
            if (existing.Task is { } stale) _ = DisposeLaterAsync(stale);
        }
    }

    private static async Task DisposeLaterAsync(Task<T> task)
    {
        try { await (await task).DisposeAsync(); }
        catch (Exception) { /* never opened */ }
    }

    public async ValueTask DisposeAsync()
    {
        Task<T>[] pending;
        lock (_gate)
        {
            _disposed = true;
            pending = _ready.Values.Select(item => item.Task).ToArray();
            _ready.Clear();
        }
        foreach (var task in pending) await DisposeLaterAsync(task);
    }
}
