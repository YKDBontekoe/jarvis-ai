using System.Text.Json;
using Jarvis.Agents;
using Jarvis.Application.Settings;

namespace Jarvis.Api.Realtime.Engines;

/// <summary>
/// Codex CLI realtime speech-to-speech on the host's ChatGPT account. Jarvis tools reach Codex through the voice
/// MCP bridge (<see cref="VoiceMcpStdio"/>), which calls back into <see cref="VoiceBackendSession"/>.
/// </summary>
internal sealed class CodexRealtimeVoiceEngine(
    string codexExecutable,
    string? realtimeModel,
    string apiUrl,
    string workerSecret,
    ILogger logger) : VoiceEngineBase
{
    private CodexRealtimeSession? _codex;
    private string _assistantTranscript = "";

    public override string Name => VoiceEngines.CodexRealtime;
    public override string Description => "codex:" + (realtimeModel ?? "default");

    public override async Task StartAsync(VoiceEngineContext context, CancellationToken cancellationToken)
    {
        var (command, arguments) = VoiceMcpStdio.ResolveLaunch();
        var mcpEnv = new Dictionary<string, string>
        {
            ["JARVIS_INTERNAL_API_URL"] = apiUrl,
            ["VOICE_WORKER_SECRET"] = workerSecret,
            ["JARVIS_VOICE_CONVERSATION_ID"] = context.ConversationId.ToString(),
            ["JARVIS_VOICE_OWNER_ID"] = context.OwnerId.ToString()
        };
        foreach (var key in new[] { "PATH", "HOME", "DOTNET_ROOT", "DOTNET_HOST_PATH" })
        {
            var value = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrWhiteSpace(value)) mcpEnv[key] = value;
        }

        var mcp = VoiceMcpStdio.McpServerConfig(command, arguments, mcpEnv);
        _codex = await CodexRealtimeSession.StartAsync(codexExecutable, VoiceSpeech.SanitizeVoice(context.Voice),
            string.IsNullOrWhiteSpace(realtimeModel) ? null : realtimeModel, mcp, context.Instructions,
            cancellationToken);
        _codex.StartNotifications(OnNotificationAsync);
        _ = WatchExitAsync(_codex);
    }

    private async Task WatchExitAsync(CodexRealtimeSession codex)
    {
        try
        {
            await codex.WaitForExitAsync(Lifetime.Token);
            if (!Lifetime.IsCancellationRequested)
            {
                logger.LogError("Codex app-server exited while the voice session was still live.");
                Complete("Codex voice stopped.");
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    public override void PushMicrophone(ReadOnlySpan<short> pcm24, double capturedAt) => _codex?.AppendMicrophone(pcm24);

    public override async Task SpeakNoticeAsync(string text, CancellationToken cancellationToken)
    {
        if (_codex is not null) await _codex.SpeakAsync(text, cancellationToken);
    }

    private Task OnNotificationAsync(JsonElement message, CancellationToken cancellationToken)
    {
        foreach (var evt in Translate(message, ref _assistantTranscript, logger)) Emit(evt);
        return Task.CompletedTask;
    }

    /// <summary>Maps one Codex app-server realtime notification to engine events.</summary>
    internal static IReadOnlyList<VoiceEngineEvent> Translate(JsonElement message, ref string assistantTranscript,
        ILogger? logger = null)
    {
        var method = message.TryGetProperty("method", out var methodElement) ? methodElement.GetString() : null;
        if (!message.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object)
            return [];
        var role = parameters.TryGetProperty("role", out var roleElement) ? roleElement.GetString() : null;
        switch (method)
        {
            case "thread/realtime/transcript/delta":
            {
                var delta = String(parameters, "delta");
                var partial = String(parameters, "text");
                if (role == "user")
                {
                    var text = partial ?? delta;
                    return string.IsNullOrWhiteSpace(text) ? [] : [new VoiceEngineEvent.UserTranscript(text, false)];
                }
                if (role != "assistant") return [];
                if (delta is not null) assistantTranscript += delta;
                else if (partial is not null)
                    assistantTranscript = partial.StartsWith(assistantTranscript, StringComparison.Ordinal)
                        ? partial
                        : assistantTranscript + partial;
                return assistantTranscript.Length == 0
                    ? []
                    : [new VoiceEngineEvent.AssistantTranscript(assistantTranscript, false)];
            }
            case "thread/realtime/transcript/done":
            {
                var text = String(parameters, "text")?.Trim();
                if (role == "assistant")
                {
                    if (!string.IsNullOrWhiteSpace(text)) assistantTranscript = text;
                    var done = assistantTranscript;
                    assistantTranscript = "";
                    return string.IsNullOrWhiteSpace(done)
                        ? [new VoiceEngineEvent.ResponseDone(null)]
                        : [new VoiceEngineEvent.AssistantTranscript(done, true), new VoiceEngineEvent.ResponseDone(null)];
                }
                if (role != "user" || string.IsNullOrWhiteSpace(text)) return [];
                assistantTranscript = "";
                return [new VoiceEngineEvent.UserTranscript(text, true)];
            }
            case "thread/realtime/outputAudio/delta":
                return Audio(parameters, logger) is { } pcm ? [new VoiceEngineEvent.AssistantAudio(pcm, null)] : [];
            case "thread/realtime/error":
                var error = String(parameters, "message") ?? "unknown error";
                logger?.LogError("Codex realtime error: {Message}", error);
                return [new VoiceEngineEvent.Failed(error, false)];
            default:
                return [];
        }
    }

    private static short[]? Audio(JsonElement parameters, ILogger? logger)
    {
        if (!parameters.TryGetProperty("audio", out var audio) || audio.ValueKind != JsonValueKind.Object) return null;
        try
        {
            var sampleRate = audio.TryGetProperty("sampleRate", out var rate) && rate.TryGetInt32(out var parsedRate)
                ? parsedRate
                : VoicePcm.Rate;
            var channels = audio.TryGetProperty("numChannels", out var channelElement) &&
                           channelElement.TryGetInt32(out var parsedChannels)
                ? parsedChannels
                : 1;
            if (sampleRate != VoicePcm.Rate || channels != 1) return null;
            return VoicePcm.ToInt16(Convert.FromBase64String(audio.GetProperty("data").GetString() ?? ""));
        }
        catch (Exception exception) when (exception is FormatException or InvalidOperationException or ArgumentException)
        {
            logger?.LogWarning(exception, "Codex voice returned an invalid audio chunk.");
            return null;
        }
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public override async ValueTask DisposeAsync()
    {
        if (_codex is not null) await _codex.DisposeAsync();
        await base.DisposeAsync();
    }
}
