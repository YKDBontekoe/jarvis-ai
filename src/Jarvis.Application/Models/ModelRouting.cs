using System.Text.RegularExpressions;

namespace Jarvis.Application.Models;

/// <summary>What a model is used for. Each slot has its own provider and model, chosen independently.</summary>
public static class ModelSlots
{
    /// <summary>Conversations, tool use, reflection and other main agent turns.</summary>
    public const string Primary = "primary";

    /// <summary>Memory extraction, reranking and other short structured jobs. Falls back to <see cref="Primary"/>.</summary>
    public const string Fast = "fast";

    /// <summary>Semantic memory and file search vectors. Falls back to the server's own embedding model.</summary>
    public const string Embedding = "embedding";

    /// <summary>Speech to text, both recorded audio and live streaming transcription.</summary>
    public const string SpeechToText = "stt";

    /// <summary>Text to speech, both whole clips and incremental streaming synthesis.</summary>
    public const string TextToSpeech = "tts";

    /// <summary>Native speech-to-speech model for the realtime voice engine.</summary>
    public const string Realtime = "realtime";

    /// <summary>The language model of the streaming voice pipeline. Falls back to <see cref="Fast"/>, then Primary.</summary>
    public const string Voice = "voice";

    public static IReadOnlyList<string> All { get; } =
        [Primary, Fast, Embedding, SpeechToText, TextToSpeech, Realtime, Voice];

    public static bool IsLanguage(string slot) => slot is Primary or Fast or Voice;

    public static string? Normalize(string? slot)
    {
        var value = slot?.Trim().ToLowerInvariant();
        return value switch
        {
            null or "" => null,
            "chat" => Primary,
            "speech" or "speech-to-text" or "transcription" => SpeechToText,
            "text-to-speech" => TextToSpeech,
            _ => All.Contains(value) ? value : null
        };
    }
}

/// <summary>Model providers Jarvis can route a slot to.</summary>
public static class ModelProviderIds
{
    /// <summary>The host's signed-in Codex CLI (ChatGPT account).</summary>
    public const string Codex = "codex";

    /// <summary>Vercel AI Gateway: one key for language, embedding, speech, transcription and realtime models.</summary>
    public const string Vercel = "vercel";

    public const string OpenRouter = "openrouter";

    /// <summary>ElevenLabs directly, for speech and transcription without a gateway hop.</summary>
    public const string ElevenLabs = "elevenlabs";

    /// <summary>The preferred provider for new configurations.</summary>
    public const string Preferred = Vercel;

    public static IReadOnlyList<string> All { get; } = [Vercel, OpenRouter, ElevenLabs, Codex];

    /// <summary>Providers that need an owner API key before they can be used.</summary>
    public static bool NeedsKey(string provider) => provider is Vercel or OpenRouter or ElevenLabs;

    /// <summary>Which slots a provider can serve at all. The catalog then decides per model.</summary>
    public static bool Serves(string provider, string slot) => (provider, slot) switch
    {
        (Codex, ModelSlots.Primary or ModelSlots.Fast or ModelSlots.Voice or ModelSlots.Realtime) => true,
        (Vercel, _) => true,
        (OpenRouter, ModelSlots.Realtime) => false,
        (OpenRouter, _) => true,
        (ElevenLabs, ModelSlots.SpeechToText or ModelSlots.TextToSpeech) => true,
        _ => false
    };

    public static string DisplayName(string provider) => provider switch
    {
        Vercel => "Vercel AI Gateway",
        OpenRouter => "OpenRouter",
        ElevenLabs => "ElevenLabs",
        Codex => "Codex (ChatGPT account)",
        _ => provider
    };

    public static string? Normalize(string? provider)
    {
        var value = provider?.Trim().ToLowerInvariant();
        return value switch
        {
            "ai-gateway" or "vercel-ai-gateway" or "gateway" => Vercel,
            _ => value is not null && All.Contains(value) ? value : null
        };
    }
}

/// <summary>The provider and model chosen for one slot. A null model means the provider's default (Codex only).</summary>
public sealed partial record ModelAssignment(string Provider, string? Model, string? ReasoningEffort = null,
    string? Voice = null)
{
    public static readonly IReadOnlyList<string> ReasoningEfforts =
        ["none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra"];

    public ModelAssignment Normalize(string slot)
    {
        var provider = ModelProviderIds.Normalize(Provider)
                       ?? throw new ArgumentException($"Unknown model provider '{Provider}' for {slot}.", slot);
        if (!ModelProviderIds.Serves(provider, slot))
            throw new ArgumentException(
                $"{ModelProviderIds.DisplayName(provider)} cannot serve the {slot} model.", slot);
        var model = NormalizeModel(Model, slot);
        if (model is null && provider != ModelProviderIds.Codex)
            throw new ArgumentException($"Choose a {ModelProviderIds.DisplayName(provider)} model for {slot}.", slot);
        return new ModelAssignment(provider, model, NormalizeEffort(ReasoningEffort, slot), NormalizeVoice(Voice, slot));
    }

    public static string? NormalizeModel(string? value, string field)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        if (!ModelIdPattern().IsMatch(trimmed))
            throw new ArgumentException(
                "Model ids may contain letters, digits, and . _ : / @ - only (up to 200 characters).", field);
        return trimmed;
    }

    public static string? NormalizeEffort(string? value, string field)
    {
        var trimmed = value?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(trimmed)) return null;
        if (!ReasoningEfforts.Contains(trimmed))
            throw new ArgumentException("Choose a supported reasoning effort for the selected model.", field);
        return trimmed;
    }

    /// <summary>Voice ids are provider names or opaque ids, such as alloy or ElevenLabs' hpp4J3VqNfWAUOO0d1Us.</summary>
    public static string? NormalizeVoice(string? value, string field)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        if (!VoicePattern().IsMatch(trimmed))
            throw new ArgumentException("Voice ids may contain letters, digits, and . _ - only (up to 64 characters).",
                field);
        return trimmed;
    }

    [GeneratedRegex(@"^[A-Za-z0-9._:/@\-]{1,200}$")]
    private static partial Regex ModelIdPattern();

    [GeneratedRegex(@"^[A-Za-z0-9._\-]{1,64}$")]
    private static partial Regex VoicePattern();
}
