using System.Runtime.CompilerServices;
using System.Text.Json;
using Jarvis.Agents.ModelProviders;
using Jarvis.Application.Models;
using Jarvis.Application.Speech;

namespace Jarvis.Agents.Speech;

/// <summary>
/// Vercel AI Gateway's normalized realtime route (<c>/v4/ai/realtime-model</c>). The gateway translates these
/// provider-neutral events to OpenAI, Google, ElevenLabs or xAI realtime sessions server-side. Sessions last at most
/// 25 minutes, close after 5 idle minutes, and must receive a first client message within 30 seconds.
/// </summary>
public sealed class GatewayRealtimeProvider(ModelProviderEndpoints endpoints, string apiKey, string model)
    : IRealtimeVoiceProvider
{
    public async Task<IRealtimeVoiceConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        var socket = await SpeechSocket.ConnectAsync(GatewayProtocol.Socket(endpoints, "realtime-model", model),
            GatewayProtocol.Headers(apiKey, null, model), [GatewayProtocol.RealtimeSubprotocol], cancellationToken);
        return new GatewayRealtimeConnection(socket, model);
    }

    /// <summary>The turn detection each realtime vendor supports (ElevenLabs only has semantic VAD).</summary>
    public static string TurnDetectionFor(string model) =>
        model.StartsWith("elevenlabs/", StringComparison.Ordinal) || model.StartsWith("openai/", StringComparison.Ordinal)
            ? "semantic-vad"
            : "server-vad";
}

internal sealed class GatewayRealtimeConnection(SpeechSocket socket, string model) : IRealtimeVoiceConnection
{
    public string Provider => ModelProviderIds.Vercel;
    public string Model => model;

    public ValueTask ConfigureAsync(RealtimeSessionConfig config, CancellationToken cancellationToken) =>
        socket.SendJsonAsync(new
        {
            type = "session-update",
            config = new
            {
                instructions = config.Instructions,
                voice = config.Voice,
                outputModalities = new[] { "audio" },
                inputAudioFormat = new { type = "audio/pcm", rate = config.SampleRate },
                outputAudioFormat = new { type = "audio/pcm", rate = config.SampleRate },
                inputAudioTranscription = new { },
                outputAudioTranscription = new { },
                turnDetection = config.TurnDetection == "disabled"
                    ? (object)new { type = "disabled" }
                    : new { type = config.TurnDetection, silenceDurationMs = config.SilenceDurationMs },
                tools = config.Tools.Select(tool => new
                {
                    type = "function",
                    name = tool.Name,
                    description = tool.Description,
                    parameters = tool.Parameters
                }).ToArray()
            }
        }, cancellationToken);

    public ValueTask AppendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken) =>
        // Base64 grows by a third; 64 KiB of PCM stays well under the 256 KiB frame limit.
        socket.SendJsonAsync(new { type = "input-audio-append", audio = Convert.ToBase64String(pcm.Span) },
            cancellationToken);

    public ValueTask CommitAudioAsync(CancellationToken cancellationToken) =>
        socket.SendJsonAsync(new { type = "input-audio-commit" }, cancellationToken);

    public ValueTask CreateResponseAsync(CancellationToken cancellationToken) =>
        socket.SendJsonAsync(new { type = "response-create" }, cancellationToken);

    public ValueTask CancelResponseAsync(CancellationToken cancellationToken) =>
        socket.SendJsonAsync(new { type = "response-cancel" }, cancellationToken);

    public ValueTask SendToolResultAsync(string callId, string name, string output,
        CancellationToken cancellationToken) =>
        socket.SendJsonAsync(new
        {
            type = "conversation-item-create",
            item = new { type = "function-call-output", callId, name, output }
        }, cancellationToken);

    public ValueTask TruncateAsync(string itemId, int audioEndMs, CancellationToken cancellationToken) =>
        socket.SendJsonAsync(new
        {
            type = "conversation-item-truncate", itemId, contentIndex = 0, audioEndMs = Math.Max(0, audioEndMs)
        }, cancellationToken);

    public async IAsyncEnumerable<RealtimeEvent> ReadEventsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var message in socket.ReadAllAsync(cancellationToken))
        {
            if (!message.IsText) continue;
            RealtimeEvent? parsed;
            try { parsed = Parse(message.Data); }
            catch (JsonException) { continue; }
            if (parsed is not null) yield return parsed;
        }
        yield return new RealtimeEvent(RealtimeEventTypes.Error,
            Message: socket.CloseDescription ?? "The realtime session closed.", Status: "closed");
    }

    internal static RealtimeEvent? Parse(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json);
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var typeElement)) return null;
        string? Str(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
        return new RealtimeEvent(typeElement.GetString() ?? "", Str("responseId"), Str("itemId"), Str("delta"),
            Str("transcript") ?? Str("text"), Str("callId"), Str("name"), Str("arguments"), Str("message"),
            Str("status"));
    }

    public ValueTask DisposeAsync() => socket.DisposeAsync();
}
