using Jarvis.Agents;
using Jarvis.Agents.ModelProviders;
using Jarvis.Agents.Speech;
using Jarvis.Api.Endpoints;
using Jarvis.Api.Security;
using Jarvis.Application.Conversations;
using Jarvis.Application.Models;
using Jarvis.Application.Settings;
using Microsoft.Extensions.AI;

namespace Jarvis.Api.Realtime.Engines;

/// <summary>An engine and the owner scope its providers were resolved in; disposing it releases both.</summary>
public sealed class VoiceEngineLease(IVoiceEngine engine, AsyncServiceScope? scope) : IAsyncDisposable
{
    public IVoiceEngine Engine { get; } = engine;

    public async ValueTask DisposeAsync()
    {
        await Engine.DisposeAsync();
        if (scope is { } owned) await owned.DisposeAsync();
    }
}

/// <summary>Builds the owner's chosen voice engine, and the Codex realtime engine as the fallback.</summary>
public sealed class VoiceEngineFactory(
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    CodexExecutable codex,
    VoiceToolInvoker tools,
    ILoggerFactory loggers)
{
    public async Task<VoiceEngineLease> CreateAsync(Guid ownerId, Guid conversationId, CancellationToken cancellationToken)
    {
        var scope = scopes.CreateOwnerScope(ownerId);
        try
        {
            var services = scope.ServiceProvider;
            var settings = services.GetRequiredService<IOwnerSettingsStore>();
            var voice = await settings.GetAsync<VoiceSettings>(ownerId, SettingsSections.Voice, cancellationToken)
                        ?? VoiceSettings.Default;
            var models = await settings.GetAsync<ModelSettings>(ownerId, SettingsSections.Models, cancellationToken)
                         ?? ModelSettings.Default;
            var engine = voice.EffectiveEngine;
            var missing = await VoiceEngineReadiness.ReasonAsync(engine, models,
                services.GetRequiredService<ModelProviderKeys>(), ownerId, cancellationToken);
            var built = missing is null
                ? await BuildAsync(engine, ownerId, conversationId, voice, models, services, cancellationToken)
                : null;
            if (built is not null) return new VoiceEngineLease(built, scope);
            loggers.CreateLogger<VoiceEngineFactory>().LogWarning(
                "Voice engine {Engine} is not usable ({Reason}); using Codex realtime.", engine, missing ?? "unavailable");
            await scope.DisposeAsync();
            return new VoiceEngineLease(CreateCodex(), null);
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }

    public IVoiceEngine CreateCodex()
    {
        var workerSecret = configuration["Voice:WorkerSecret"] ??
                           throw new InvalidOperationException("Voice:WorkerSecret is not configured.");
        return new CodexRealtimeVoiceEngine(codex.Resolve(), configuration["Codex:ModelClasses:Realtime"],
            LiveKitAccess.LoopbackApiUrl(configuration), workerSecret, loggers.CreateLogger<CodexRealtimeVoiceEngine>());
    }

    private async Task<IVoiceEngine?> BuildAsync(string engine, Guid ownerId, Guid conversationId,
        VoiceSettings voice, ModelSettings models, IServiceProvider services, CancellationToken cancellationToken)
    {
        var speech = services.GetRequiredService<SpeechResolver>();
        switch (engine)
        {
            case VoiceEngines.NativeRealtime:
                var realtime = await speech.GetRealtimeAsync(ownerId, cancellationToken);
                return realtime is null
                    ? null
                    : new NativeRealtimeVoiceEngine(realtime.Provider, realtime.Assignment.Model!, tools,
                        loggers.CreateLogger<NativeRealtimeVoiceEngine>());
            case VoiceEngines.Cascade:
                var transcriber = await speech.GetTranscriberAsync(ownerId, cancellationToken);
                var synthesizer = await speech.GetSynthesizerAsync(ownerId, cancellationToken);
                if (transcriber is null || synthesizer is null) return null;
                var chat = await services.GetRequiredService<IChatClientResolver>()
                    .GetSlotChatClientAsync(ownerId, ModelSlots.Voice, cancellationToken);
                var conversations = services.GetRequiredService<IConversationStore>();
                return new CascadeVoiceEngine(transcriber, synthesizer,
                    context => new ChatVoiceTurnModel(chat, context.Instructions, context.Tools, tools, ownerId,
                        conversationId),
                    ct => LoadHistoryAsync(conversations, conversationId, ct),
                    new CascadeOptions(voice.Speculation, voice.Backchannels,
                        models.Assignment(ModelSlots.TextToSpeech)?.Voice),
                    loggers.CreateLogger<CascadeVoiceEngine>());
            default:
                return null;
        }
    }

    /// <summary>The last turns of the conversation, so a voice reply continues what was said in text.</summary>
    internal static async Task<IReadOnlyList<ChatMessage>> LoadHistoryAsync(IConversationStore conversations,
        Guid conversationId, CancellationToken cancellationToken)
    {
        var page = await conversations.GetMessagePageAsync(conversationId, null, 20, cancellationToken);
        return page.Items
            .Where(message => message.Role is "user" or "assistant" && !string.IsNullOrWhiteSpace(message.Content))
            .Select(message => new ChatMessage(message.Role == "user" ? ChatRole.User : ChatRole.Assistant,
                message.Content.Length > 4_000 ? message.Content[..4_000] : message.Content))
            .ToArray();
    }

    /// <summary>The voice id the engine speaks with, for the session response.</summary>
    public static string? VoiceFor(string engine, ModelSettings models, string? codexVoice) => engine switch
    {
        VoiceEngines.NativeRealtime => models.Assignment(ModelSlots.Realtime)?.Voice,
        VoiceEngines.Cascade => models.Assignment(ModelSlots.TextToSpeech)?.Voice,
        _ => codexVoice
    };
}
