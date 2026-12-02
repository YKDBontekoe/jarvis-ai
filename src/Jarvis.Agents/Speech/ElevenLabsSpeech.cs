using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Jarvis.Agents.ModelProviders;
using Jarvis.Application.Models;
using Jarvis.Application.Speech;

namespace Jarvis.Agents.Speech;

/// <summary>
/// ElevenLabs text to speech without a gateway hop. Streaming uses one persistent multi-context WebSocket
/// (<c>/v1/text-to-speech/{voice}/multi-stream-input</c>): every reply is a new context on the already-open
/// connection, so a reply never pays for a handshake, and an interruption closes only that reply's context.
/// </summary>
public sealed class ElevenLabsSpeechSynthesizer(HttpClient http, ModelProviderEndpoints endpoints, string apiKey,
    string model, string? defaultVoice) : ISpeechSynthesizer, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<Task<MultiContextConnection>>> _connections = new();

    public string Provider => ModelProviderIds.ElevenLabs;
    public string Model => model;

    public async Task<SynthesizedSpeech> SynthesizeAsync(SpeechSynthesisRequest request,
        CancellationToken cancellationToken)
    {
        var voice = request.Voice ?? defaultVoice
                    ?? throw new ArgumentException("Choose an ElevenLabs voice.", nameof(request));
        var format = request.Format.IsPcm ? $"pcm_{request.Format.SampleRate ?? 24000}" : "mp3_44100_128";
        using var message = new HttpRequestMessage(HttpMethod.Post,
            new Uri(endpoints.ElevenLabs, $"v1/text-to-speech/{Uri.EscapeDataString(voice)}?output_format={format}"))
        {
            Content = System.Net.Http.Json.JsonContent.Create(new
            {
                text = request.Text, model_id = model, language_code = request.Language
            }, options: SpeechJson.Options)
        };
        message.Headers.Add("xi-api-key", apiKey);
        using var response = await http.SendAsync(message, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"ElevenLabs speech failed ({(int)response.StatusCode}).", null,
                response.StatusCode);
        return new SynthesizedSpeech(await response.Content.ReadAsByteArrayAsync(cancellationToken), request.Format);
    }

    public async Task<IStreamingSynthesis> OpenStreamAsync(string? voice, int sampleRate,
        CancellationToken cancellationToken)
    {
        voice ??= defaultVoice ?? throw new ArgumentException("Choose an ElevenLabs voice.", nameof(voice));
        var key = $"{voice}|{sampleRate}";
        for (var attempt = 0; ; attempt++)
        {
            var lazy = _connections.GetOrAdd(key, _ => new Lazy<Task<MultiContextConnection>>(() =>
                MultiContextConnection.ConnectAsync(endpoints, apiKey, model, voice, sampleRate)));
            try
            {
                var connection = await lazy.Value.WaitAsync(cancellationToken);
                if (connection.IsOpen) return await connection.OpenContextAsync(cancellationToken);
            }
            catch (Exception) when (attempt == 0 && !cancellationToken.IsCancellationRequested) { }
            _connections.TryRemove(new KeyValuePair<string, Lazy<Task<MultiContextConnection>>>(key, lazy));
            if (attempt > 0) throw new HttpRequestException("Could not open an ElevenLabs speech stream.");
        }
    }

    /// <summary>Opens the persistent connection before the first reply needs it.</summary>
    public Task WarmAsync(string? voice, int sampleRate) =>
        (voice ?? defaultVoice) is null
            ? Task.CompletedTask
            : _connections.GetOrAdd($"{voice ?? defaultVoice}|{sampleRate}", _ =>
                new Lazy<Task<MultiContextConnection>>(() =>
                    MultiContextConnection.ConnectAsync(endpoints, apiKey, model, (voice ?? defaultVoice)!, sampleRate)))
                .Value;

    public async ValueTask DisposeAsync()
    {
        foreach (var lazy in _connections.Values)
            if (lazy.IsValueCreated)
                try { await (await lazy.Value).DisposeAsync(); }
                catch (Exception) { /* never connected */ }
        _connections.Clear();
    }

    private sealed class MultiContextConnection : IAsyncDisposable
    {
        private readonly SpeechSocket _socket;
        private readonly int _sampleRate;
        private readonly ConcurrentDictionary<string, Channel<SpeechAudioChunk>> _contexts = new();
        private readonly Task _route;

        private MultiContextConnection(SpeechSocket socket, int sampleRate)
        {
            _socket = socket;
            _sampleRate = sampleRate;
            _route = RouteAsync();
        }

        public bool IsOpen => _socket.IsOpen;

        public static async Task<MultiContextConnection> ConnectAsync(ModelProviderEndpoints endpoints, string apiKey,
            string model, string voice, int sampleRate)
        {
            var uri = new Uri(ModelProviderEndpoints.ToWebSocket(endpoints.ElevenLabs),
                $"v1/text-to-speech/{Uri.EscapeDataString(voice)}/multi-stream-input?model_id={Uri.EscapeDataString(model)}" +
                $"&output_format=pcm_{sampleRate}&inactivity_timeout=180&auto_mode=true");
            var socket = await SpeechSocket.ConnectAsync(uri,
                new Dictionary<string, string> { ["xi-api-key"] = apiKey }, [], CancellationToken.None);
            return new MultiContextConnection(socket, sampleRate);
        }

        public async Task<IStreamingSynthesis> OpenContextAsync(CancellationToken cancellationToken)
        {
            var id = "jarvis-" + Guid.NewGuid().ToString("N")[..12];
            var channel = Channel.CreateUnbounded<SpeechAudioChunk>();
            _contexts[id] = channel;
            // A context starts with a single space; it carries no speech.
            await _socket.SendJsonAsync(new Dictionary<string, object> { ["text"] = " ", ["context_id"] = id },
                cancellationToken);
            return new Context(this, id, channel);
        }

        private async Task RouteAsync()
        {
            await foreach (var message in _socket.ReadAllAsync(CancellationToken.None))
            {
                if (!message.IsText) continue;
                try
                {
                    using var document = JsonDocument.Parse(message.Data);
                    var root = document.RootElement;
                    var id = Str(root, "contextId") ?? Str(root, "context_id");
                    if (id is null || !_contexts.TryGetValue(id, out var channel)) continue;
                    if (Str(root, "audio") is { Length: > 0 } audio)
                        channel.Writer.TryWrite(new SpeechAudioChunk(Convert.FromBase64String(audio), _sampleRate, id));
                    if (root.TryGetProperty("isFinal", out var final) && final.ValueKind == JsonValueKind.True ||
                        root.TryGetProperty("is_final", out var final2) && final2.ValueKind == JsonValueKind.True)
                    {
                        channel.Writer.TryComplete();
                        _contexts.TryRemove(id, out _);
                    }
                }
                catch (Exception exception) when (exception is JsonException or FormatException) { }
            }
            foreach (var channel in _contexts.Values)
                channel.Writer.TryComplete(new HttpRequestException("The ElevenLabs speech connection closed."));
        }

        private static string? Str(JsonElement root, string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        public ValueTask SendAsync(object payload, CancellationToken cancellationToken) =>
            _socket.SendJsonAsync(payload, cancellationToken);

        public void Forget(string id)
        {
            if (_contexts.TryRemove(id, out var channel)) channel.Writer.TryComplete();
        }

        public async ValueTask DisposeAsync()
        {
            try { await _socket.SendJsonAsync(new { close_socket = true }, CancellationToken.None); }
            catch (Exception) { /* closing anyway */ }
            await _socket.DisposeAsync();
            try { await _route.WaitAsync(TimeSpan.FromSeconds(1)); } catch (Exception) { }
        }

        private sealed class Context(MultiContextConnection owner, string id, Channel<SpeechAudioChunk> audio)
            : IStreamingSynthesis
        {
            private bool _done;

            public ValueTask SendTextAsync(string delta, CancellationToken cancellationToken) =>
                _done || delta.Length == 0
                    ? ValueTask.CompletedTask
                    : owner.SendAsync(new Dictionary<string, object> { ["text"] = delta, ["context_id"] = id },
                        cancellationToken);

            public async ValueTask CompleteAsync(CancellationToken cancellationToken)
            {
                if (_done) return;
                _done = true;
                await owner.SendAsync(new Dictionary<string, object> { ["context_id"] = id, ["flush"] = true },
                    cancellationToken);
                await owner.SendAsync(new Dictionary<string, object> { ["context_id"] = id, ["close_context"] = true },
                    cancellationToken);
            }

            public async ValueTask AbortAsync()
            {
                _done = true;
                owner.Forget(id);
                try
                {
                    await owner.SendAsync(new Dictionary<string, object> { ["context_id"] = id, ["close_context"] = true },
                        CancellationToken.None);
                }
                catch (Exception) { /* the connection is gone already */ }
            }

            public IAsyncEnumerable<SpeechAudioChunk> ReadAudioAsync(CancellationToken cancellationToken) =>
                audio.Reader.ReadAllAsync(cancellationToken);

            public async ValueTask DisposeAsync()
            {
                if (!_done) await AbortAsync();
                owner.Forget(id);
            }
        }
    }
}

/// <summary>
/// ElevenLabs Scribe directly: <c>POST /v1/speech-to-text</c> for recorded audio and the realtime WebSocket
/// (<c>/v1/speech-to-text/realtime</c>, manual commit) for live audio, so Jarvis decides when a turn ends.
/// </summary>
public sealed class ElevenLabsSpeechTranscriber(HttpClient http, ModelProviderEndpoints endpoints, string apiKey,
    string model) : ISpeechTranscriber
{
    public string Provider => ModelProviderIds.ElevenLabs;
    public string Model => model;
    public bool SupportsStreaming => model.EndsWith("_realtime", StringComparison.Ordinal);

    public async Task<SpeechTranscript> TranscribeAsync(byte[] audio, string mediaType, string? language,
        CancellationToken cancellationToken)
    {
        using var form = new MultipartFormDataContent();
        // Recorded audio always goes to the batch model, even when the realtime model is selected.
        form.Add(new StringContent(SupportsStreaming ? ModelProviders.Catalog.ElevenLabsCatalogSource.ScribeBatch : model),
            "model_id");
        if (language is not null) form.Add(new StringContent(language), "language_code");
        var file = new ByteArrayContent(audio);
        file.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        form.Add(file, "file", "audio" + SpeechAudio.Extension(mediaType));
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoints.ElevenLabs, "v1/speech-to-text"))
        {
            Content = form
        };
        message.Headers.Add("xi-api-key", apiKey);
        using var response = await http.SendAsync(message, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"ElevenLabs transcription failed ({(int)response.StatusCode}).", null,
                response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var root = document.RootElement;
        return new SpeechTranscript(root.TryGetProperty("text", out var text) ? text.GetString() ?? "" : "",
            root.TryGetProperty("language_code", out var lang) ? lang.GetString() : null, null);
    }

    public async Task<IStreamingTranscription> OpenStreamAsync(int sampleRate, string? language,
        CancellationToken cancellationToken)
    {
        var query = $"v1/speech-to-text/realtime?model_id={Uri.EscapeDataString(model)}&audio_format=pcm_{sampleRate}" +
                    "&commit_strategy=manual" + (language is null ? "" : "&language_code=" + Uri.EscapeDataString(language));
        var socket = await SpeechSocket.ConnectAsync(new Uri(ModelProviderEndpoints.ToWebSocket(endpoints.ElevenLabs), query),
            new Dictionary<string, string> { ["xi-api-key"] = apiKey }, [], cancellationToken);
        return new Stream(socket, sampleRate);
    }

    private sealed class Stream(SpeechSocket socket, int sampleRate) : IStreamingTranscription
    {
        public ValueTask SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken) =>
            socket.SendJsonAsync(new
            {
                message_type = "input_audio_chunk",
                audio_base_64 = Convert.ToBase64String(pcm.Span),
                commit = false,
                sample_rate = sampleRate
            }, cancellationToken);

        public ValueTask CommitAsync(CancellationToken cancellationToken) =>
            socket.SendJsonAsync(new
            {
                message_type = "input_audio_chunk", audio_base_64 = "", commit = true, sample_rate = sampleRate
            }, cancellationToken);

        public async IAsyncEnumerable<TranscriptionEvent> ReadEventsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var message in socket.ReadAllAsync(cancellationToken))
            {
                if (!message.IsText) continue;
                TranscriptionEvent? next = null;
                using (var document = JsonDocument.Parse(message.Data))
                {
                    var root = document.RootElement;
                    var type = root.TryGetProperty("message_type", out var t) ? t.GetString() : null;
                    var text = root.TryGetProperty("text", out var x) && x.ValueKind == JsonValueKind.String
                        ? x.GetString() ?? ""
                        : "";
                    next = type switch
                    {
                        "partial_transcript" => new TranscriptionEvent.Partial(text),
                        "committed_transcript" or "committed_transcript_with_timestamps" =>
                            new TranscriptionEvent.Final(text),
                        { } other when other.Contains("error", StringComparison.OrdinalIgnoreCase) =>
                            new TranscriptionEvent.Failed(root.TryGetProperty("error", out var e) ? e.ToString() : other),
                        _ => null
                    };
                }
                if (next is not null) yield return next;
            }
        }

        public ValueTask DisposeAsync() => socket.DisposeAsync();
    }
}
