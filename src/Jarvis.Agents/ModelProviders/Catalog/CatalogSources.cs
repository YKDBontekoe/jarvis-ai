using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Jarvis.Application.Models;

namespace Jarvis.Agents.ModelProviders.Catalog;

/// <summary>Reads one provider's live model list. Implementations never hold a list of models of their own.</summary>
public interface IModelCatalogSource
{
    string Provider { get; }

    /// <summary>True when the catalog itself needs the owner's key (it is then cached per key).</summary>
    bool CatalogNeedsKey { get; }

    Task<IReadOnlyList<CatalogModel>> FetchAsync(string? apiKey, CancellationToken cancellationToken);

    /// <summary>Speaker voices for a speech or realtime model; empty when the provider has no voice listing.</summary>
    Task<IReadOnlyList<CatalogVoice>> ListVoicesAsync(string model, string? apiKey, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<CatalogVoice>>([]);
}

/// <summary>The named HttpClient every catalog source uses.</summary>
public static class CatalogHttp
{
    public const string Name = "jarvis-model-catalog";

    public static HttpClient Create(IServiceProvider services) =>
        Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<IHttpClientFactory>(services).CreateClient(Name);
}

internal static class CatalogJson
{
    public static string? String(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static IReadOnlyList<string> Strings(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!).ToArray()
            : [];

    public static int? Int(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number > 0
            ? number
            : null;

    public static bool Bool(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.True;

    /// <summary>Reads a decimal that providers send as a string ("0.00004") or a number.</summary>
    public static decimal? Decimal(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)) return number;
        return value.ValueKind == JsonValueKind.String &&
               decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    public static DateTimeOffset? UnixSeconds(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds) && seconds > 0
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;

    public static void AddPrice(List<CatalogPrice> prices, string kind, string unit, decimal? perUnit, decimal scale)
    {
        if (perUnit is not { } value || value < 0) return;
        prices.Add(new CatalogPrice(kind, unit, decimal.Round(value * scale, 6)));
    }

    public static async Task<JsonDocument> GetJsonAsync(HttpClient http, Uri uri, Action<HttpRequestHeaders>? headers,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        headers?.Invoke(request.Headers);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }
}

/// <summary>
/// Vercel AI Gateway's public catalog (<c>GET /v1/models</c>). Every entry carries a <c>type</c> (language,
/// embedding, speech, transcription, realtime, …), input/output modalities, tags such as <c>tool-use</c> or
/// <c>websocket-transcription</c>, and per-unit pricing.
/// </summary>
public sealed class VercelGatewayCatalogSource(HttpClient http, ModelProviderEndpoints endpoints) : IModelCatalogSource
{
    public string Provider => ModelProviderIds.Vercel;
    public bool CatalogNeedsKey => false;

    public async Task<IReadOnlyList<CatalogModel>> FetchAsync(string? apiKey, CancellationToken cancellationToken)
    {
        using var document = await CatalogJson.GetJsonAsync(http, new Uri(endpoints.VercelOpenAi, "models"), null,
            cancellationToken);
        return Parse(document.RootElement);
    }

    public Task<IReadOnlyList<CatalogVoice>> ListVoicesAsync(string model, string? apiKey,
        CancellationToken cancellationToken) =>
        Task.FromResult(KnownVoices.ForModel(model));

    public static IReadOnlyList<CatalogModel> Parse(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return [];
        var models = new List<CatalogModel>();
        foreach (var item in data.EnumerateArray())
        {
            var id = CatalogJson.String(item, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            var type = CatalogJson.String(item, "type");
            var tags = CatalogJson.Strings(item, "tags");
            var modalities = item.TryGetProperty("modalities", out var m) ? m : default;
            var input = CatalogJson.Strings(modalities, "input");
            var output = CatalogJson.Strings(modalities, "output");
            var parameters = CatalogJson.Strings(item, "supported_parameters");
            var efforts = ReasoningEfforts(item);
            var slots = new List<string>();
            string? unavailable = null;
            switch (type)
            {
                case "language":
                    slots.AddRange([ModelSlots.Primary, ModelSlots.Fast, ModelSlots.Voice]);
                    break;
                case "embedding":
                    slots.Add(ModelSlots.Embedding);
                    break;
                case "speech" when !tags.Contains("music") && !tags.Contains("sound-effects"):
                    slots.Add(ModelSlots.TextToSpeech);
                    break;
                case "transcription":
                    slots.Add(ModelSlots.SpeechToText);
                    break;
                case "realtime":
                    slots.Add(ModelSlots.Realtime);
                    // GPT-Live uses a separate endpoint with client-managed delegation, not the normalized
                    // realtime route Jarvis speaks.
                    if (id.StartsWith("openai/gpt-live", StringComparison.Ordinal))
                        unavailable = "Uses the separate GPT-Live endpoint, which Jarvis does not support yet.";
                    break;
            }
            if (slots.Count == 0) continue;
            var deprecated = item.TryGetProperty("deprecated_at", out var deprecatedAt) &&
                             deprecatedAt.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
            var capabilities = new CatalogCapabilities(
                Tools: tags.Contains("tool-use") || parameters.Contains("tools"),
                Vision: tags.Contains("vision") || input.Contains("image"),
                Reasoning: tags.Contains("reasoning") || efforts.Count > 0 || parameters.Contains("reasoning"),
                ReasoningEfforts: efforts,
                Streaming: type == "realtime" || tags.Any(tag => tag.StartsWith("websocket-", StringComparison.Ordinal)),
                AudioInput: input.Contains("audio") || tags.Contains("audio-input"),
                AudioOutput: output.Contains("audio"));
            models.Add(new CatalogModel(ModelProviderIds.Vercel, id, CatalogJson.String(item, "name") ?? id,
                CatalogJson.String(item, "description"), slots, input, output,
                CatalogJson.Int(item, "context_window"), capabilities,
                Pricing(item.TryGetProperty("pricing", out var pricing) ? pricing : default),
                Available: unavailable is null && !deprecated,
                Unavailable: unavailable ?? (deprecated ? "Deprecated by the provider." : null),
                Released: CatalogJson.UnixSeconds(item, "released"), Tags: tags));
        }
        return models.OrderBy(model => model.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IReadOnlyList<string> ReasoningEfforts(JsonElement item)
    {
        if (!item.TryGetProperty("reasoning_options", out var options) || options.ValueKind != JsonValueKind.Array)
            return [];
        foreach (var option in options.EnumerateArray())
            if (CatalogJson.String(option, "type") == "effort")
                return CatalogJson.Strings(option, "values")
                    .Where(value => ModelAssignment.ReasoningEfforts.Contains(value)).ToArray();
        return [];
    }

    private static IReadOnlyList<CatalogPrice> Pricing(JsonElement pricing)
    {
        var prices = new List<CatalogPrice>();
        if (pricing.ValueKind != JsonValueKind.Object) return prices;
        const decimal million = 1_000_000m;
        var perCharacter = CatalogJson.Decimal(pricing, "speech_input_character_cost");
        var perSecond = CatalogJson.Decimal(pricing, "transcription_duration_cost_per_second");
        if (perCharacter is null && perSecond is null)
        {
            CatalogJson.AddPrice(prices, CatalogPriceKinds.Input, CatalogPriceUnits.MillionTokens,
                CatalogJson.Decimal(pricing, "input"), million);
            CatalogJson.AddPrice(prices, CatalogPriceKinds.Output, CatalogPriceUnits.MillionTokens,
                CatalogJson.Decimal(pricing, "output"), million);
            CatalogJson.AddPrice(prices, CatalogPriceKinds.CachedInput, CatalogPriceUnits.MillionTokens,
                CatalogJson.Decimal(pricing, "input_cache_read"), million);
        }
        CatalogJson.AddPrice(prices, CatalogPriceKinds.Characters, CatalogPriceUnits.MillionCharacters, perCharacter,
            million);
        CatalogJson.AddPrice(prices, CatalogPriceKinds.AudioDuration, CatalogPriceUnits.Minute, perSecond, 60m);
        CatalogJson.AddPrice(prices, CatalogPriceKinds.AudioInput, CatalogPriceUnits.MillionTokens,
            CatalogJson.Decimal(pricing, "audio_input_token_cost"), million);
        CatalogJson.AddPrice(prices, CatalogPriceKinds.AudioOutput, CatalogPriceUnits.MillionTokens,
            CatalogJson.Decimal(pricing, "audio_output_token_cost"), million);
        CatalogJson.AddPrice(prices, CatalogPriceKinds.SessionDuration, CatalogPriceUnits.Minute,
            CatalogJson.Decimal(pricing, "realtime_session_duration_cost_per_second"), 60m);
        return prices;
    }
}

/// <summary>
/// OpenRouter's catalog. Plain <c>/models</c> lists text-output models; embedding, speech and transcription models
/// are listed with <c>?output_modalities=</c>. A modality the deployment does not offer is skipped, not an error.
/// </summary>
public sealed class OpenRouterCatalogSource(HttpClient http, ModelProviderEndpoints endpoints) : IModelCatalogSource
{
    public string Provider => ModelProviderIds.OpenRouter;
    public bool CatalogNeedsKey => false;

    public async Task<IReadOnlyList<CatalogModel>> FetchAsync(string? apiKey, CancellationToken cancellationToken)
    {
        using var text = await CatalogJson.GetJsonAsync(http, new Uri(endpoints.OpenRouter, "models"), null,
            cancellationToken);
        var models = Parse(text.RootElement, ModelKindText).ToList();
        foreach (var modality in new[] { "embeddings", "speech", "transcription" })
        {
            try
            {
                using var document = await CatalogJson.GetJsonAsync(http,
                    new Uri(endpoints.OpenRouter, "models?output_modalities=" + modality), null, cancellationToken);
                models.AddRange(Parse(document.RootElement, modality));
            }
            catch (HttpRequestException)
            {
                // Older deployments and proxies do not support this filter; the text list still works.
            }
        }
        return models.DistinctBy(model => (model.Id, string.Join(',', model.Slots)))
            .OrderBy(model => model.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public Task<IReadOnlyList<CatalogVoice>> ListVoicesAsync(string model, string? apiKey,
        CancellationToken cancellationToken) =>
        Task.FromResult(KnownVoices.ForModel(model));

    private const string ModelKindText = "text";

    public static IReadOnlyList<CatalogModel> Parse(JsonElement root, string listedAs)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return [];
        var models = new List<CatalogModel>();
        foreach (var item in data.EnumerateArray())
        {
            var id = CatalogJson.String(item, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            var architecture = item.TryGetProperty("architecture", out var a) ? a : default;
            var input = CatalogJson.Strings(architecture, "input_modalities");
            var output = CatalogJson.Strings(architecture, "output_modalities");
            var parameters = CatalogJson.Strings(item, "supported_parameters");
            var kind = output.Contains("embeddings") || listedAs == "embeddings" ? "embeddings"
                : listedAs is "speech" or "transcription" ? listedAs
                : output.Contains("audio") && !output.Contains("text") ? "speech"
                : "text";
            string[] slots = kind switch
            {
                "embeddings" => [ModelSlots.Embedding],
                "speech" => [ModelSlots.TextToSpeech],
                "transcription" => [ModelSlots.SpeechToText],
                _ => [ModelSlots.Primary, ModelSlots.Fast, ModelSlots.Voice]
            };
            var reasoning = parameters.Contains("reasoning") || parameters.Contains("reasoning_effort");
            var pricing = item.TryGetProperty("pricing", out var p) ? p : default;
            var prices = new List<CatalogPrice>();
            const decimal million = 1_000_000m;
            CatalogJson.AddPrice(prices, CatalogPriceKinds.Input, CatalogPriceUnits.MillionTokens,
                CatalogJson.Decimal(pricing, "prompt"), million);
            CatalogJson.AddPrice(prices, CatalogPriceKinds.Output, CatalogPriceUnits.MillionTokens,
                CatalogJson.Decimal(pricing, "completion"), million);
            CatalogJson.AddPrice(prices, CatalogPriceKinds.CachedInput, CatalogPriceUnits.MillionTokens,
                CatalogJson.Decimal(pricing, "input_cache_read"), million);
            CatalogJson.AddPrice(prices, CatalogPriceKinds.AudioInput, CatalogPriceUnits.MillionTokens,
                CatalogJson.Decimal(pricing, "audio"), million);
            models.Add(new CatalogModel(ModelProviderIds.OpenRouter, id, CatalogJson.String(item, "name") ?? id,
                CatalogJson.String(item, "description"), slots, input, output,
                CatalogJson.Int(item, "context_length"),
                new CatalogCapabilities(
                    Tools: parameters.Contains("tools"),
                    Vision: input.Contains("image"),
                    Reasoning: reasoning,
                    // OpenRouter normalizes reasoning to these three levels across providers.
                    ReasoningEfforts: reasoning ? ["low", "medium", "high"] : [],
                    AudioInput: input.Contains("audio"),
                    AudioOutput: output.Contains("audio")),
                prices, Released: CatalogJson.UnixSeconds(item, "created")));
        }
        return models;
    }
}

/// <summary>The models the installed Codex CLI reports for the host's ChatGPT account.</summary>
public sealed class CodexCatalogSource(CodexInstallation codex) : IModelCatalogSource
{
    /// <summary>The id of the one Codex realtime entry; Codex picks the realtime model from its own config.</summary>
    public const string RealtimeModelId = "codex-realtime";

    public string Provider => ModelProviderIds.Codex;
    public bool CatalogNeedsKey => false;

    public async Task<IReadOnlyList<CatalogModel>> FetchAsync(string? apiKey, CancellationToken cancellationToken)
    {
        var status = await codex.GetStatusAsync(cancellationToken);
        if (status.Error is not null) throw new HttpRequestException(status.Error);
        var models = status.Models.Where(model => !model.Hidden).Select(model => new CatalogModel(
            ModelProviderIds.Codex, model.Model, model.DisplayName, model.Description,
            [ModelSlots.Primary, ModelSlots.Fast, ModelSlots.Voice], model.InputModalities, ["text"], null,
            new CatalogCapabilities(Tools: true, Vision: model.SupportsImages,
                Reasoning: model.SupportedReasoningEfforts.Count > 0,
                ReasoningEfforts: model.SupportedReasoningEfforts.Select(effort => effort.ReasoningEffort).ToArray()),
            [], Tags: model.IsDefault ? ["default"] : null)).ToList();
        models.Add(new CatalogModel(ModelProviderIds.Codex, RealtimeModelId, "Codex realtime",
            "Speech-to-speech through the Codex CLI on the host's ChatGPT account.", [ModelSlots.Realtime],
            ["audio", "text"], ["audio", "text"], null,
            new CatalogCapabilities(Tools: true, Streaming: true, AudioInput: true, AudioOutput: true), []));
        return models;
    }

    public async Task<IReadOnlyList<CatalogVoice>> ListVoicesAsync(string model, string? apiKey,
        CancellationToken cancellationToken)
    {
        var status = await codex.GetStatusAsync(cancellationToken);
        return status.Voices.Voices.Select(voice => new CatalogVoice(voice.Id, voice.Name,
            voice.IsDefault ? "Default" : null)).ToArray();
    }
}

/// <summary>
/// ElevenLabs directly: <c>GET /v1/models</c> for synthesis models and <c>GET /v1/voices</c> for the account's
/// voices, both with the <c>xi-api-key</c> header. Scribe transcription models are not in that list, so the two
/// documented Scribe ids are added (batch and realtime).
/// </summary>
public sealed class ElevenLabsCatalogSource(HttpClient http, ModelProviderEndpoints endpoints) : IModelCatalogSource
{
    public const string ScribeBatch = "scribe_v2";
    public const string ScribeRealtime = "scribe_v2_realtime";

    public string Provider => ModelProviderIds.ElevenLabs;
    public bool CatalogNeedsKey => true;

    public async Task<IReadOnlyList<CatalogModel>> FetchAsync(string? apiKey, CancellationToken cancellationToken)
    {
        if (apiKey is null) return [];
        using var document = await CatalogJson.GetJsonAsync(http, new Uri(endpoints.ElevenLabs, "v1/models"),
            headers => headers.Add("xi-api-key", apiKey), cancellationToken);
        var models = new List<CatalogModel>();
        if (document.RootElement.ValueKind == JsonValueKind.Array)
            foreach (var item in document.RootElement.EnumerateArray())
            {
                var id = CatalogJson.String(item, "model_id");
                if (string.IsNullOrWhiteSpace(id) || !CatalogJson.Bool(item, "can_do_text_to_speech")) continue;
                var prices = new List<CatalogPrice>();
                // character_cost_multiplier is relative to the account plan, not a USD price; leave pricing empty.
                models.Add(new CatalogModel(ModelProviderIds.ElevenLabs, id, CatalogJson.String(item, "name") ?? id,
                    CatalogJson.String(item, "description"), [ModelSlots.TextToSpeech], ["text"], ["audio"], null,
                    new CatalogCapabilities(Streaming: true, AudioOutput: true), prices));
            }
        models.Add(new CatalogModel(ModelProviderIds.ElevenLabs, ScribeRealtime, "Scribe v2 Realtime",
            "Streaming speech to text with partial and committed transcripts.", [ModelSlots.SpeechToText],
            ["audio"], ["text"], null, new CatalogCapabilities(Streaming: true, AudioInput: true), []));
        models.Add(new CatalogModel(ModelProviderIds.ElevenLabs, ScribeBatch, "Scribe v2",
            "Speech to text for recorded audio.", [ModelSlots.SpeechToText], ["audio"], ["text"], null,
            new CatalogCapabilities(AudioInput: true), []));
        return models;
    }

    public async Task<IReadOnlyList<CatalogVoice>> ListVoicesAsync(string model, string? apiKey,
        CancellationToken cancellationToken)
    {
        if (apiKey is null) return KnownVoices.ForModel("elevenlabs/" + model);
        using var document = await CatalogJson.GetJsonAsync(http, new Uri(endpoints.ElevenLabs, "v1/voices"),
            headers => headers.Add("xi-api-key", apiKey), cancellationToken);
        if (!document.RootElement.TryGetProperty("voices", out var voices) || voices.ValueKind != JsonValueKind.Array)
            return [];
        return voices.EnumerateArray().Select(voice => (Id: CatalogJson.String(voice, "voice_id"), Voice: voice))
            .Where(item => !string.IsNullOrWhiteSpace(item.Id))
            .Select(item => new CatalogVoice(item.Id!, CatalogJson.String(item.Voice, "name") ?? item.Id!,
                CatalogJson.String(item.Voice, "category"), CatalogJson.String(item.Voice, "preview_url")))
            .ToArray();
    }
}

/// <summary>
/// Voices for providers whose catalogs do not list them. These are each vendor's documented built-in voice names,
/// not models; any other voice id can still be typed in.
/// </summary>
public static class KnownVoices
{
    private static readonly CatalogVoice[] OpenAi =
    [
        new("alloy", "Alloy"), new("ash", "Ash"), new("ballad", "Ballad"), new("coral", "Coral"),
        new("echo", "Echo"), new("fable", "Fable"), new("nova", "Nova"), new("onyx", "Onyx"),
        new("sage", "Sage"), new("shimmer", "Shimmer"), new("verse", "Verse"), new("marin", "Marin"),
        new("cedar", "Cedar")
    ];

    // ElevenLabs default voices used in the AI Gateway documentation.
    private static readonly CatalogVoice[] ElevenLabs =
    [
        new("hpp4J3VqNfWAUOO0d1Us", "Bella", "Warm, professional"),
        new("CwhRBWXzGAHq8TQ4Fs17", "Roger", "Relaxed, conversational")
    ];

    private static readonly CatalogVoice[] Google =
        [new("Kore", "Kore"), new("Puck", "Puck"), new("Zephyr", "Zephyr"), new("Charon", "Charon")];

    public static IReadOnlyList<CatalogVoice> ForModel(string model)
    {
        var vendor = model.Split('/', 2)[0].ToLowerInvariant();
        return vendor switch
        {
            "openai" => OpenAi,
            "elevenlabs" => ElevenLabs,
            "google" => Google,
            _ => []
        };
    }
}
