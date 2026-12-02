using System.Diagnostics;
using System.Text.Json;
using Jarvis.Agents;
using Jarvis.Agents.ModelProviders;
using Jarvis.Agents.ModelProviders.Catalog;
using Jarvis.Agents.Speech;
using Jarvis.Application.Audit;
using Jarvis.Application.Conversations;
using Jarvis.Application.Memory;
using Jarvis.Application.Models;
using Jarvis.Application.Settings;
using Jarvis.Application.Speech;
using Jarvis.Api.Errors;

namespace Jarvis.Api.Endpoints;

/// <summary>
/// The owner's model routing. The version 1 fields (provider, chat/fast/embedding model) stay for older clients;
/// <see cref="Assignments"/> carries the per-purpose choice.
/// </summary>
public sealed record ModelSettingsDto(string Provider, string? ChatModel, string? FastModel, string? ReasoningEffort,
    string? EmbeddingModel, bool OpenRouterKeyConfigured, IReadOnlyList<string> Providers,
    int Version = ModelSettings.CurrentVersion,
    IReadOnlyDictionary<string, ModelAssignment>? Assignments = null,
    IReadOnlyDictionary<string, IReadOnlyList<ModelAssignment>>? Fallbacks = null,
    IReadOnlyList<ModelProviderStatusDto>? ProviderStatuses = null,
    IReadOnlyList<string>? Slots = null);

public sealed record ModelProviderStatusDto(string Id, string Name, bool NeedsKey, bool KeyConfigured,
    bool Preferred, IReadOnlyList<string> Slots, ProviderHealth Health);

/// <summary>Which embedding model serves semantic memory search ("local", a provider id, or "none") and its progress.</summary>
public sealed record EmbeddingStatusDto(string Source, string? Model, int ActiveMemories, int EmbeddedMemories,
    bool? Reachable = null);

/// <summary>
/// Either the version 1 fields, or <see cref="Assignments"/>: slot → choice, where null clears the slot. Slots not in
/// the request keep their saved value. <see cref="Fallbacks"/> replaces the fallback list of each slot it names.
/// </summary>
public sealed record SaveModelSettingsRequest(string? Provider, string? ChatModel, string? FastModel,
    string? ReasoningEffort, string? EmbeddingModel,
    Dictionary<string, ModelAssignment?>? Assignments = null,
    Dictionary<string, List<ModelAssignment>?>? Fallbacks = null);

public sealed record CodexModelDto(string Id, string Model, string DisplayName, string? Description, bool IsDefault,
    bool Hidden, bool SupportsImages, IReadOnlyList<string> InputModalities,
    IReadOnlyList<ReasoningEffortOption> SupportedReasoningEfforts, string? DefaultReasoningEffort);
/// <summary>The Codex CLI Jarvis runs. Its version is managed by Jarvis (<see cref="CodexVersion.Pinned"/>).</summary>
public sealed record CodexInstallationDto(string? InstalledVersion, string PinnedVersion, bool MatchesPinnedVersion,
    bool UsingManagedInstall, string? Error, IReadOnlyList<CodexModelDto> Models);

public sealed record CatalogListingDto(string Slot, IReadOnlyList<CatalogModel> Models, int Total,
    IReadOnlyList<CatalogProviderError> Errors);

/// <summary>The version 1 OpenRouter catalog row, kept for older clients.</summary>
public sealed record OpenRouterModelDto(string Id, string Name, int? ContextLength, decimal? PromptPricePerMillion,
    decimal? CompletionPricePerMillion, bool SupportsTools, bool SupportsImages,
    IReadOnlyList<string> SupportedReasoningEfforts);

public sealed record SpeechPreviewRequest(string? Provider, string? Model, string? Voice, string? Text);

internal static class ModelSettingsEndpoints
{
    private const string TestPhrase = "Hello, this is Jarvis. How can I help you today?";

    public static RouteGroupBuilder MapModelSettingsEndpoints(this RouteGroupBuilder api, ILogger logger)
    {
        var models = api.MapGroup("/settings/models");

        models.MapGet("", async (IOwnerSettingsStore settings, ModelProviderKeys keys, ProviderHealthMonitor health,
                ICurrentUser currentUser, CancellationToken ct) =>
            Results.Ok(await ToDtoAsync(currentUser.OwnerId, settings, keys, health, ct)))
            .WithName("GetModelSettings");

        models.MapGet("/embedding", async (IChatClientResolver resolver, IMemoryIndexRepository index,
                ICurrentUser currentUser, CancellationToken ct) =>
            {
                var model = await resolver.GetEmbeddingModelAsync(currentUser.OwnerId, ct);
                return Results.Ok(ToEmbeddingStatus(model?.Name, await index.GetStatusAsync(currentUser.OwnerId, ct),
                    model is null ? null : await IsReachableAsync(model, ct)));
            }).WithName("GetEmbeddingStatus");

        models.MapPut("", async (SaveModelSettingsRequest request, IOwnerSettingsStore settings,
            ModelProviderKeys keys, ProviderHealthMonitor health, IAuditEventStore audit, ICurrentUser currentUser,
            ModelAssignmentValidator validator, CancellationToken ct) =>
        {
            var current = await settings.GetAsync<ModelSettings>(currentUser.OwnerId, SettingsSections.Models, ct)
                          ?? ModelSettings.Default;
            ModelSettings normalized;
            try
            {
                normalized = Build(request, current).Normalize();
            }
            catch (ArgumentException exception)
            {
                return EndpointHelpers.Invalid(exception.ParamName is { Length: > 0 } field && field != "Provider"
                    ? field
                    : "provider", exception.Message);
            }
            if (await validator.ValidateAsync(currentUser.OwnerId, normalized, current, ct) is { } problem)
                return EndpointHelpers.Invalid(problem.Field, problem.Message);
            await settings.SaveAsync(currentUser.OwnerId, SettingsSections.Models, normalized, ct);
            await EndpointHelpers.TryAppendAuditAsync(audit, logger, currentUser.OwnerId, "settings",
                "models.updated", "moderate", true, null,
                JsonSerializer.Serialize(normalized.Assignments?.ToDictionary(pair => pair.Key,
                    pair => $"{pair.Value.Provider}:{pair.Value.Model}")), ct);
            return Results.Ok(await ToDtoAsync(currentUser.OwnerId, settings, keys, health, ct));
        }).WithName("SaveModelSettings");

        models.MapPut("/providers/{provider}/key", async (string provider, SaveIntegrationSecretRequest request,
            ModelProviderKeys keys, IOwnerSettingsStore settings, ProviderHealthMonitor health,
            ProviderHealthChecker checker, IAuditEventStore audit, ICurrentUser currentUser, CancellationToken ct) =>
        {
            if (ModelProviderIds.Normalize(provider) is not { } id || !ModelProviderIds.NeedsKey(id))
                return EndpointHelpers.Invalid("provider", "That provider does not take an API key.");
            if (ModelProviderKeys.Validate(request.Value) is not { } key)
                return EndpointHelpers.Invalid("value", $"Paste the {ModelProviderIds.DisplayName(id)} API key without spaces.");
            await keys.SaveAsync(currentUser.OwnerId, id, key, ct);
            await checker.CheckAsync(id, key, ct);
            await EndpointHelpers.TryAppendAuditAsync(audit, logger, currentUser.OwnerId, "settings",
                "models.key_saved", "moderate", true, null, JsonSerializer.Serialize(new { provider = id }), ct);
            return Results.Ok(await ToDtoAsync(currentUser.OwnerId, settings, keys, health, ct));
        }).WithName("SaveModelProviderKey");

        models.MapDelete("/providers/{provider}/key", async (string provider, ModelProviderKeys keys,
            IOwnerSettingsStore settings, ProviderHealthMonitor health, IAuditEventStore audit,
            ICurrentUser currentUser, CancellationToken ct) =>
        {
            if (ModelProviderIds.Normalize(provider) is not { } id || !ModelProviderIds.NeedsKey(id))
                return EndpointHelpers.Invalid("provider", "That provider does not take an API key.");
            await RemoveProviderAsync(currentUser.OwnerId, id, keys, settings, ct);
            await EndpointHelpers.TryAppendAuditAsync(audit, logger, currentUser.OwnerId, "settings",
                "models.key_removed", "moderate", true, null, JsonSerializer.Serialize(new { provider = id }), ct);
            return Results.Ok(await ToDtoAsync(currentUser.OwnerId, settings, keys, health, ct));
        }).WithName("DeleteModelProviderKey");

        // Version 1 routes for the OpenRouter key.
        models.MapPut("/openrouter-key", async (SaveIntegrationSecretRequest request, ModelProviderKeys keys,
            IOwnerSettingsStore settings, ProviderHealthMonitor health, ICurrentUser currentUser,
            CancellationToken ct) =>
        {
            if (ModelProviderKeys.Validate(request.Value) is not { } key)
                return EndpointHelpers.Invalid("value", "Paste the OpenRouter API key without spaces.");
            await keys.SaveAsync(currentUser.OwnerId, ModelProviderIds.OpenRouter, key, ct);
            return Results.Ok(await ToDtoAsync(currentUser.OwnerId, settings, keys, health, ct));
        }).WithName("SaveOpenRouterKey");

        models.MapDelete("/openrouter-key", async (ModelProviderKeys keys, IOwnerSettingsStore settings,
            ProviderHealthMonitor health, ICurrentUser currentUser, CancellationToken ct) =>
        {
            await RemoveProviderAsync(currentUser.OwnerId, ModelProviderIds.OpenRouter, keys, settings, ct);
            return Results.Ok(await ToDtoAsync(currentUser.OwnerId, settings, keys, health, ct));
        }).WithName("DeleteOpenRouterKey");

        models.MapGet("/catalog", async (string? slot, string? provider, string? search, string? capabilities,
            string? sort, int? limit, ModelCatalogService catalog, ModelProviderKeys keys, ICurrentUser currentUser,
            CancellationToken ct) =>
        {
            if (ModelSlots.Normalize(slot) is not { } normalizedSlot)
                return EndpointHelpers.Invalid("slot", "Choose which model to list: " + string.Join(", ", ModelSlots.All) + ".");
            string? normalizedProvider = null;
            if (!string.IsNullOrWhiteSpace(provider) &&
                (normalizedProvider = ModelProviderIds.Normalize(provider)) is null)
                return EndpointHelpers.Invalid("provider", "Unknown model provider.");
            var listing = await catalog.QueryAsync(new CatalogQuery(normalizedSlot, normalizedProvider,
                    search?.Length > 200 ? search[..200] : search,
                    capabilities?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    sort, limit ?? 200),
                p => keys.GetAsync(currentUser.OwnerId, p, ct), ct);
            return Results.Ok(new CatalogListingDto(normalizedSlot, listing.Models, listing.Total, listing.Errors));
        }).WithName("ListModelCatalog");

        models.MapGet("/voices", async (string? provider, string? model, ModelCatalogService catalog,
            ModelProviderKeys keys, ICurrentUser currentUser, CancellationToken ct) =>
        {
            if (ModelProviderIds.Normalize(provider) is not { } id)
                return EndpointHelpers.Invalid("provider", "Unknown model provider.");
            var modelId = ModelAssignment.NormalizeModel(model is { Length: <= 200 } ? model : null, "model") ?? "";
            try
            {
                // ElevenLabs voices through the gateway are ElevenLabs voice ids; list the account's own voices when
                // the owner also saved an ElevenLabs key.
                if (id == ModelProviderIds.Vercel && modelId.StartsWith("elevenlabs/", StringComparison.Ordinal) &&
                    await keys.GetAsync(currentUser.OwnerId, ModelProviderIds.ElevenLabs, ct) is { } elevenLabsKey)
                    return Results.Ok(await catalog.VoicesAsync(ModelProviderIds.ElevenLabs, modelId, elevenLabsKey, ct));
                return Results.Ok(await catalog.VoicesAsync(id, modelId, await keys.GetAsync(currentUser.OwnerId, id, ct), ct));
            }
            catch (HttpRequestException exception)
            {
                logger.LogWarning(exception, "Could not list voices for {Provider}.", id);
                return ApiProblemResults.BadGateway("The provider's voice list is temporarily unavailable.");
            }
        }).WithName("ListModelVoices");

        models.MapGet("/health", async (ModelProviderKeys keys, ProviderHealthMonitor health,
                ICurrentUser currentUser, CancellationToken ct) =>
            Results.Ok(await ProviderStatusesAsync(currentUser.OwnerId, keys, health, ct)))
            .WithName("GetModelProviderHealth");

        models.MapPost("/health/{provider}", async (string provider, ModelProviderKeys keys,
            ProviderHealthChecker checker, CodexInstallation codex, ProviderHealthMonitor health,
            ICurrentUser currentUser, CancellationToken ct) =>
        {
            if (ModelProviderIds.Normalize(provider) is not { } id)
                return EndpointHelpers.Invalid("provider", "Unknown model provider.");
            if (id == ModelProviderIds.Codex)
            {
                var started = Stopwatch.GetTimestamp();
                var status = await codex.GetStatusAsync(ct);
                if (status.Error is null) health.RecordSuccess(id, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                else health.RecordFailure(id, status.Error);
                return Results.Ok(health.Get(id));
            }
            return Results.Ok(await checker.CheckAsync(id, await keys.GetAsync(currentUser.OwnerId, id, ct), ct));
        }).WithName("CheckModelProviderHealth");

        models.MapGet("/codex", async (CodexInstallation codex, CancellationToken ct) =>
            Results.Ok(ToCodexDto(await codex.GetStatusAsync(ct))))
            .WithName("GetCodexInstallation");
        // ChatGPT sign-in for the server's Codex CLI, so nobody needs a shell on the host. Starting is only possible
        // while Codex is signed out.
        models.MapGet("/codex/sign-in", async (CodexSignIn signIn, CancellationToken ct) =>
            Results.Ok(await signIn.GetStatusAsync(ct)))
            .WithName("GetCodexSignIn");

        models.MapPost("/codex/sign-in", async (CodexSignIn signIn, IAuditEventStore audit, ICurrentUser currentUser,
            CancellationToken ct) =>
        {
            try
            {
                var status = await signIn.StartAsync(ct);
                await EndpointHelpers.TryAppendAuditAsync(audit, logger, currentUser.OwnerId, "settings",
                    "codex.sign_in_started", "moderate", true, null, null, ct);
                return Results.Ok(status);
            }
            catch (InvalidOperationException exception)
            {
                return Results.Conflict(new { error = "codex_sign_in", message = exception.Message });
            }
        }).WithName("StartCodexSignIn");

        // Version 1 catalog route: OpenRouter chat models in the old row shape.
        models.MapGet("/openrouter/catalog", async (string? search, ModelCatalogService catalog,
            CancellationToken ct) =>
        {
            var listing = await catalog.QueryAsync(new CatalogQuery(ModelSlots.Fast, ModelProviderIds.OpenRouter,
                search, Limit: string.IsNullOrWhiteSpace(search) ? 300 : 100), _ => Task.FromResult<string?>(null), ct);
            if (listing.Errors.Count > 0 && listing.Models.Count == 0)
                return ApiProblemResults.BadGateway("OpenRouter's model list is temporarily unavailable.");
            return Results.Ok(listing.Models.Select(model => new OpenRouterModelDto(model.Id, model.Name,
                model.ContextLength, model.Price(CatalogPriceKinds.Input), model.Price(CatalogPriceKinds.Output),
                model.Capabilities.Tools, model.Capabilities.Vision, model.Capabilities.Efforts)).ToArray());
        }).WithName("ListOpenRouterModels");

        models.MapPost("/test", async (string? slot, IChatClientResolver resolver, SpeechResolver speech,
            IOwnerSettingsStore settings, ICurrentUser currentUser, CancellationToken ct) =>
        {
            var normalizedSlot = ModelSlots.Normalize(slot) ?? ModelSlots.Primary;
            var current = await settings.GetAsync<ModelSettings>(currentUser.OwnerId, SettingsSections.Models, ct)
                          ?? ModelSettings.Default;
            return Results.Ok(await TestSlotAsync(currentUser.OwnerId, normalizedSlot, current, resolver, speech, ct));
        }).WithName("TestModelSettings");

        // A short spoken sample of a speech model and voice (the saved one unless the request names another).
        models.MapPost("/speech/preview", async (SpeechPreviewRequest request, SpeechResolver speech,
            ICurrentUser currentUser, CancellationToken ct) =>
        {
            var current = await speech.GetSettingsAsync(currentUser.OwnerId, ct);
            var saved = current.Assignment(ModelSlots.TextToSpeech);
            ModelAssignment assignment;
            try
            {
                assignment = request.Provider is null && request.Model is null && saved is not null
                    ? saved with { Voice = request.Voice ?? saved.Voice }
                    : new ModelAssignment(request.Provider ?? saved?.Provider ?? ModelProviderIds.Vercel,
                        request.Model ?? saved?.Model, null, request.Voice ?? saved?.Voice)
                        .Normalize(ModelSlots.TextToSpeech);
            }
            catch (ArgumentException exception)
            {
                return EndpointHelpers.Invalid("model", exception.Message);
            }
            var text = string.IsNullOrWhiteSpace(request.Text) ? TestPhrase : request.Text.Trim();
            if (text.Length > 300) return EndpointHelpers.Invalid("text", "Keep a preview under 300 characters.");
            if (await speech.CreateSynthesizerAsync(currentUser.OwnerId, assignment, ct) is not { } synthesizer)
                return EndpointHelpers.Invalid("provider",
                    $"Save a {ModelProviderIds.DisplayName(assignment.Provider)} API key first.");
            var started = Stopwatch.GetTimestamp();
            try
            {
                var clip = await synthesizer.SynthesizeAsync(
                    new SpeechSynthesisRequest(text, assignment.Voice, SpeechAudioFormat.Mp3), ct);
                await speech.RecordAsync(currentUser.OwnerId, assignment.Provider, assignment.Model!,
                    Jarvis.Application.Usage.UsagePurposes.Speech, text.Length, 0, Stopwatch.GetElapsedTime(started),
                    Jarvis.Application.Usage.UsageOutcomes.Completed);
                return Results.File(clip.Audio, clip.Format.MediaType);
            }
            catch (HttpRequestException exception)
            {
                logger.LogWarning(exception, "Speech preview failed for {Provider} {Model}.", assignment.Provider,
                    assignment.Model);
                return ApiProblemResults.BadGateway("The speech model did not answer: " + Short(exception.Message));
            }
            finally
            {
                if (synthesizer is IAsyncDisposable disposable) await disposable.DisposeAsync();
            }
        }).WithName("PreviewSpeech");

        return api;
    }

    internal static ModelSettings Build(SaveModelSettingsRequest request, ModelSettings current)
    {
        if (request.Assignments is null && request.Fallbacks is null)
            return new ModelSettings(request.Provider ?? ModelSettings.Codex, request.ChatModel, request.FastModel,
                request.ReasoningEffort, request.EmbeddingModel);
        var result = current;
        foreach (var (slot, assignment) in request.Assignments ?? [])
        {
            var normalized = ModelSlots.Normalize(slot)
                             ?? throw new ArgumentException($"Unknown model slot '{slot}'.", "assignments");
            result = result.WithAssignment(normalized, assignment);
        }
        if (request.Fallbacks is not null)
        {
            var fallbacks = new Dictionary<string, IReadOnlyList<ModelAssignment>>(
                result.Fallbacks ?? new Dictionary<string, IReadOnlyList<ModelAssignment>>(), StringComparer.Ordinal);
            foreach (var (slot, list) in request.Fallbacks)
            {
                var normalized = ModelSlots.Normalize(slot)
                                 ?? throw new ArgumentException($"Unknown model slot '{slot}'.", "fallbacks");
                if (list is null || list.Count == 0) fallbacks.Remove(normalized);
                else fallbacks[normalized] = list;
            }
            result = result with { Fallbacks = fallbacks };
        }
        // Normalize() keeps v2 assignments; make sure even an untouched v1 document is carried over.
        return result.Assignments is null ? result.WithAssignment(ModelSlots.Primary, result.Assignment(ModelSlots.Primary)) : result;
    }

    private static async Task RemoveProviderAsync(Guid ownerId, string provider, ModelProviderKeys keys,
        IOwnerSettingsStore settings, CancellationToken ct)
    {
        await keys.DeleteAsync(ownerId, provider, ct);
        var current = await settings.GetAsync<ModelSettings>(ownerId, SettingsSections.Models, ct);
        if (current is null) return;
        var updated = current;
        foreach (var slot in ModelSlots.All)
            if (updated.Assignment(slot)?.Provider == provider)
                updated = updated.WithAssignment(slot,
                    slot == ModelSlots.Primary ? new ModelAssignment(ModelProviderIds.Codex, null) : null);
        if (updated.Fallbacks is { } fallbacks)
            updated = updated with
            {
                Fallbacks = fallbacks.ToDictionary(pair => pair.Key,
                        pair => (IReadOnlyList<ModelAssignment>)pair.Value.Where(item => item.Provider != provider).ToArray())
                    .Where(pair => pair.Value.Count > 0).ToDictionary(pair => pair.Key, pair => pair.Value)
            };
        if (!updated.Equals(current))
            await settings.SaveAsync(ownerId, SettingsSections.Models, updated, ct);
        var voice = await settings.GetAsync<VoiceSettings>(ownerId, SettingsSections.Voice, ct);
        if (voice is not null && voice.EffectiveEngine != VoiceEngines.CodexRealtime &&
            !await VoiceEngineReadiness.IsReadyAsync(voice.EffectiveEngine, updated, keys, ownerId, ct))
            await settings.SaveAsync(ownerId, SettingsSections.Voice, voice with { Engine = VoiceEngines.CodexRealtime }, ct);
    }

    internal static async Task<ModelConnectionTest> TestSlotAsync(Guid ownerId, string slot, ModelSettings current,
        IChatClientResolver resolver, SpeechResolver speech, CancellationToken ct)
    {
        var assignment = current.Effective(slot) ?? new ModelAssignment(ModelProviderIds.Codex, null);
        var started = Stopwatch.GetTimestamp();
        try
        {
            switch (slot)
            {
                case ModelSlots.Primary or ModelSlots.Fast or ModelSlots.Voice:
                    var client = await resolver.GetSlotChatClientAsync(ownerId, slot, ct);
                    return await ModelConnectionTester.TestChatAsync(client, assignment.Provider, assignment.Model, ct, slot);
                case ModelSlots.Embedding:
                    var embedding = await resolver.GetEmbeddingModelAsync(ownerId, ct);
                    if (embedding is null)
                        return new ModelConnectionTest(false, "none", null, 0, "No embedding model is configured.", slot);
                    var vectors = await embedding.Generator.GenerateAsync(["ping"], cancellationToken: ct);
                    return new ModelConnectionTest(vectors.Count == 1, assignment.Provider, embedding.Name,
                        Elapsed(started), vectors.Count == 1 ? null : "No vector was returned.", slot);
                case ModelSlots.TextToSpeech:
                    if (await speech.GetSynthesizerAsync(ownerId, ct) is not { } synthesizer)
                        return NotConfigured(slot);
                    try
                    {
                        var clip = await synthesizer.SynthesizeAsync(
                            new SpeechSynthesisRequest(TestPhrase, assignment.Voice, SpeechAudioFormat.Mp3), ct);
                        return new ModelConnectionTest(clip.Audio.Length > 0, synthesizer.Provider, synthesizer.Model,
                            Elapsed(started), clip.Audio.Length > 0 ? null : "No audio was returned.", slot,
                            Detail: $"{clip.Audio.Length / 1024} KB of audio");
                    }
                    finally
                    {
                        if (synthesizer is IAsyncDisposable disposable) await disposable.DisposeAsync();
                    }
                case ModelSlots.SpeechToText:
                    if (await speech.GetTranscriberAsync(ownerId, ct) is not { } transcriber)
                        return NotConfigured(slot);
                    // Round trip: the configured voice says the test phrase, the transcriber must hear it back.
                    if (await speech.GetSynthesizerAsync(ownerId, ct) is not { } voice)
                        return new ModelConnectionTest(false, transcriber.Provider, transcriber.Model, 0,
                            "Choose a text-to-speech model too; the test transcribes a spoken sample.", slot);
                    byte[] sample;
                    try
                    {
                        sample = (await voice.SynthesizeAsync(new SpeechSynthesisRequest(TestPhrase,
                            current.Assignment(ModelSlots.TextToSpeech)?.Voice, SpeechAudioFormat.Mp3), ct)).Audio;
                    }
                    finally
                    {
                        if (voice is IAsyncDisposable disposable) await disposable.DisposeAsync();
                    }
                    started = Stopwatch.GetTimestamp();
                    var transcript = await transcriber.TranscribeAsync(sample, "audio/mpeg", null, ct);
                    var heard = transcript.Text.Contains("Jarvis", StringComparison.OrdinalIgnoreCase);
                    return new ModelConnectionTest(heard, transcriber.Provider, transcriber.Model, Elapsed(started),
                        heard ? null : "The transcript did not match the spoken sample.", slot,
                        Detail: Short(transcript.Text));
                case ModelSlots.Realtime:
                    if (assignment.Provider == ModelProviderIds.Codex)
                        return new ModelConnectionTest(true, ModelProviderIds.Codex, assignment.Model, 0, null, slot,
                            Detail: "Codex realtime starts with each voice session.");
                    if (await speech.GetRealtimeAsync(ownerId, ct) is not { } realtime) return NotConfigured(slot);
                    await using (var connection = await realtime.Provider.ConnectAsync(ct))
                    {
                        await connection.ConfigureAsync(new RealtimeSessionConfig(
                            "Reply with the single word OK.", assignment.Voice, [], 24_000, "disabled"), ct);
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeout.CancelAfter(TimeSpan.FromSeconds(10));
                        await foreach (var evt in connection.ReadEventsAsync(timeout.Token))
                        {
                            if (evt.Type == RealtimeEventTypes.Error)
                                return new ModelConnectionTest(false, assignment.Provider, assignment.Model,
                                    Elapsed(started), Short(evt.Message ?? "The realtime session failed."), slot);
                            if (evt.Type is "session-created" or "session-updated" or "session-started")
                                return new ModelConnectionTest(true, assignment.Provider, assignment.Model,
                                    Elapsed(started), null, slot, Detail: "Realtime session opened.");
                        }
                    }
                    return new ModelConnectionTest(false, assignment.Provider, assignment.Model, Elapsed(started),
                        "The realtime session did not start.", slot);
                default:
                    return NotConfigured(slot);
            }
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            return ModelConnectionTester.Failed(assignment.Provider, assignment.Model, started, exception, slot);
        }
    }

    private static ModelConnectionTest NotConfigured(string slot) =>
        new(false, "none", null, 0, "This model is not configured, or its provider has no API key.", slot);

    private static long Elapsed(long started) => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    private static string Short(string text) => text.Length > 200 ? text[..200] : text;

    /// <summary>
    /// "server:" models come from the deployment's own embedding endpoint (the bundled local model); other prefixes
    /// name the owner's provider. The owner's choice wins over the server default.
    /// </summary>
    internal static EmbeddingStatusDto ToEmbeddingStatus(string? modelName, MemoryIndexStatus status,
        bool? reachable = null)
    {
        const string Local = "server:";
        if (modelName is null) return new EmbeddingStatusDto("none", null, status.Active, status.Embedded, reachable);
        if (modelName.StartsWith(Local, StringComparison.Ordinal))
            return new EmbeddingStatusDto("local", modelName[Local.Length..], status.Active, status.Embedded, reachable);
        var separator = modelName.IndexOf(':');
        var source = separator > 0 ? modelName[..separator] : ModelProviderIds.OpenRouter;
        return new EmbeddingStatusDto(source, separator > 0 ? modelName[(separator + 1)..] : modelName, status.Active,
            status.Embedded, reachable);
    }

    /// <summary>Embeds one word so Settings can tell "still indexing" from "the embedding server does not answer".</summary>
    private static async Task<bool> IsReachableAsync(EmbeddingModel model, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await model.Generator.GenerateAsync(["ping"], cancellationToken: timeout.Token);
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    internal static async Task<IReadOnlyList<ModelProviderStatusDto>> ProviderStatusesAsync(Guid ownerId,
        ModelProviderKeys keys, ProviderHealthMonitor health, CancellationToken ct)
    {
        var configured = await keys.ConfiguredAsync(ownerId, ct);
        return ModelProviderIds.All.Select(id => new ModelProviderStatusDto(id, ModelProviderIds.DisplayName(id),
            ModelProviderIds.NeedsKey(id), configured.GetValueOrDefault(id), id == ModelProviderIds.Preferred,
            ModelSlots.All.Where(slot => ModelProviderIds.Serves(id, slot)).ToArray(), health.Get(id))).ToArray();
    }

    private static async Task<ModelSettingsDto> ToDtoAsync(Guid ownerId, IOwnerSettingsStore settings,
        ModelProviderKeys keys, ProviderHealthMonitor health, CancellationToken ct)
    {
        var current = await settings.GetAsync<ModelSettings>(ownerId, SettingsSections.Models, ct) ?? ModelSettings.Default;
        var assignments = new Dictionary<string, ModelAssignment>(StringComparer.Ordinal);
        foreach (var slot in ModelSlots.All)
            if (current.Assignment(slot) is { } assignment)
                assignments[slot] = assignment;
        var statuses = await ProviderStatusesAsync(ownerId, keys, health, ct);
        return new ModelSettingsDto(current.Provider, current.ChatModel, current.FastModel, current.ReasoningEffort,
            current.EmbeddingModel,
            statuses.First(status => status.Id == ModelProviderIds.OpenRouter).KeyConfigured, ModelSettings.Providers,
            ModelSettings.CurrentVersion, assignments,
            current.Fallbacks ?? new Dictionary<string, IReadOnlyList<ModelAssignment>>(), statuses, ModelSlots.All);
    }

    private static CodexInstallationDto ToCodexDto(CodexInstallationStatus status) =>
        new(status.InstalledVersion, status.PinnedVersion, status.MatchesPinnedVersion, status.UsingManagedInstall,
            status.Error,
            status.Models.Select(model => new CodexModelDto(model.Id, model.Model, model.DisplayName, model.Description,
                model.IsDefault, model.Hidden, model.SupportsImages, model.InputModalities,
                model.SupportedReasoningEfforts, model.DefaultReasoningEffort)).ToArray());
}
