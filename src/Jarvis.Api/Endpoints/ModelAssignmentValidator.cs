using Jarvis.Agents;
using Jarvis.Agents.ModelProviders;
using Jarvis.Agents.ModelProviders.Catalog;
using Jarvis.Application.Models;
using Jarvis.Application.Settings;

namespace Jarvis.Api.Endpoints;

public sealed record ModelValidationProblem(string Field, string Message);

/// <summary>
/// Refuses model choices that cannot work: a provider without a key, a model that is not in the provider's live
/// catalog, a model of the wrong kind for its slot, a chat model without tool calling, or an unsupported reasoning
/// effort. A model that was already saved is not re-checked, so a catalog outage never blocks unrelated edits; a
/// new model is only accepted once the catalog confirms it.
/// </summary>
public sealed class ModelAssignmentValidator(ModelCatalogService catalog, ModelProviderKeys keys,
    CodexInstallation codex, ILogger<ModelAssignmentValidator> logger)
{
    public async Task<ModelValidationProblem?> ValidateAsync(Guid ownerId, ModelSettings settings,
        ModelSettings previous, CancellationToken ct)
    {
        foreach (var slot in ModelSlots.All)
        {
            if (settings.Assignment(slot) is not { } assignment) continue;
            if (await CheckAsync(ownerId, slot, assignment, previous.Assignment(slot), ct) is { } problem)
                return problem with { Field = Field(slot) };
            foreach (var fallback in settings.FallbacksFor(slot))
                if (await CheckAsync(ownerId, slot, fallback,
                        previous.FallbacksFor(slot).FirstOrDefault(item => item == fallback), ct) is { } fallbackProblem)
                    return fallbackProblem with { Field = "fallbacks." + slot };
        }
        return null;
    }

    private async Task<ModelValidationProblem?> CheckAsync(Guid ownerId, string slot, ModelAssignment assignment,
        ModelAssignment? saved, CancellationToken ct)
    {
        var what = ModelCompatibility.Describe(slot);
        var provider = ModelProviderIds.DisplayName(assignment.Provider);
        if (ModelProviderIds.NeedsKey(assignment.Provider) &&
            !await keys.IsConfiguredAsync(ownerId, assignment.Provider, ct))
            return Problem($"Save a {provider} API key before choosing it for the {what} model.");
        if (assignment.Provider == ModelProviderIds.Codex) return await CheckCodexAsync(slot, assignment, ct);
        if (assignment == saved) return null;

        CatalogModel? model;
        try
        {
            model = await catalog.FindAsync(assignment.Provider, assignment.Model!,
                await keys.GetAsync(ownerId, assignment.Provider, ct), ct);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException
                                              or System.Text.Json.JsonException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Could not verify {Model} against the {Provider} catalog.", assignment.Model,
                assignment.Provider);
            return Problem($"{provider}'s model list is unavailable, so the new {what} model cannot be checked. " +
                           "Try again shortly.");
        }
        if (model is null)
            return Problem($"{assignment.Model} is not in {provider}'s model list.");
        if (ModelCompatibility.Check(slot, model) is { } incompatible) return Problem(incompatible);
        if (assignment.ReasoningEffort is { } effort && model.Capabilities.Efforts.Count > 0 &&
            !model.Capabilities.Efforts.Contains(effort))
            return Problem($"{model.Name} does not support '{effort}' reasoning effort.");
        if (slot is ModelSlots.TextToSpeech or ModelSlots.Realtime && assignment.Voice is null &&
            assignment.Model!.StartsWith("elevenlabs/", StringComparison.Ordinal) ||
            slot == ModelSlots.TextToSpeech && assignment.Provider == ModelProviderIds.ElevenLabs && assignment.Voice is null)
            return Problem("Choose a voice for the ElevenLabs model.");
        return null;
    }

    private async Task<ModelValidationProblem?> CheckCodexAsync(string slot, ModelAssignment assignment,
        CancellationToken ct)
    {
        if (slot == ModelSlots.Realtime)
            return assignment.Model is null or CodexCatalogSource.RealtimeModelId
                ? null
                : Problem("Codex realtime uses the model configured for the host's Codex CLI.");
        if (assignment.Model is null && assignment.ReasoningEffort is null) return null;
        var status = await codex.GetStatusAsync(ct);
        if (status.Error is not null) return null; // Codex is not installed here; the turn will report it.
        if (assignment.Model is not null && !status.SupportsModel(assignment.Model))
            return Problem($"The installed Codex CLI does not support '{assignment.Model}'. Choose a listed model.");
        var selected = assignment.Model is null
            ? status.Models.FirstOrDefault(model => model.IsDefault)
            : status.Models.FirstOrDefault(model => model.Model == assignment.Model || model.Id == assignment.Model);
        if (assignment.ReasoningEffort is { } effort && selected is not null &&
            selected.SupportedReasoningEfforts.All(option =>
                !option.ReasoningEffort.Equals(effort, StringComparison.OrdinalIgnoreCase)))
            return Problem($"The selected Codex model does not support '{effort}' reasoning effort.");
        return null;
    }

    private static string Field(string slot) => slot switch
    {
        ModelSlots.Primary => "chatModel",
        ModelSlots.Fast => "fastModel",
        ModelSlots.Embedding => "embeddingModel",
        _ => "assignments." + slot
    };

    private static ModelValidationProblem Problem(string message) => new("", message);
}

/// <summary>Whether a voice engine has everything it needs.</summary>
public static class VoiceEngineReadiness
{
    public static async Task<bool> IsReadyAsync(string engine, ModelSettings models, ModelProviderKeys keys,
        Guid ownerId, CancellationToken ct) => await ReasonAsync(engine, models, keys, ownerId, ct) is null;

    /// <summary>Null when ready, otherwise what is missing, in words for Settings.</summary>
    public static async Task<string?> ReasonAsync(string engine, ModelSettings models, ModelProviderKeys keys,
        Guid ownerId, CancellationToken ct)
    {
        switch (engine)
        {
            case VoiceEngines.CodexRealtime:
                return null;
            case VoiceEngines.NativeRealtime:
                var realtime = models.Assignment(ModelSlots.Realtime);
                if (realtime is null || realtime.Provider == ModelProviderIds.Codex)
                    return "Choose a realtime model from Vercel AI Gateway first.";
                return await keys.IsConfiguredAsync(ownerId, realtime.Provider, ct)
                    ? null
                    : $"Save a {ModelProviderIds.DisplayName(realtime.Provider)} API key first.";
            case VoiceEngines.Cascade:
                foreach (var (slot, label) in new[]
                         {
                             (ModelSlots.SpeechToText, "speech-to-text"), (ModelSlots.TextToSpeech, "text-to-speech")
                         })
                {
                    var assignment = models.Assignment(slot);
                    if (assignment is null) return $"Choose a {label} model first.";
                    if (!await keys.IsConfiguredAsync(ownerId, assignment.Provider, ct))
                        return $"Save a {ModelProviderIds.DisplayName(assignment.Provider)} API key first.";
                }
                return null;
            default:
                return "Unknown voice engine.";
        }
    }
}
