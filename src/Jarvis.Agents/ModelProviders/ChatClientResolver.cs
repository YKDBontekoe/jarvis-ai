using Jarvis.Application.Integrations;
using Jarvis.Application.Models;
using Jarvis.Application.Settings;
using Jarvis.Application.Usage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using ChatCompletionOptions = OpenAI.Chat.ChatCompletionOptions;

namespace Jarvis.Agents.ModelProviders;

public enum ModelPurpose
{
    /// <summary>Interactive and background-task agent turns.</summary>
    Chat,
    /// <summary>Memory extraction, reranking, and other short structured jobs.</summary>
    Background,
    /// <summary>Reflection, dreaming, durable background tasks, and other deeper reasoning jobs.</summary>
    Reasoning,
    /// <summary>Image understanding such as OCR during file indexing.</summary>
    Vision,
    /// <summary>Tool-free nightly memory quality judge through the authenticated Codex CLI.</summary>
    MemoryReview
}

/// <summary>Resolves the owner's configured model provider for a purpose.</summary>
public interface IChatClientResolver
{
    Task<IChatClient> GetChatClientAsync(Guid ownerId, ModelPurpose purpose, CancellationToken cancellationToken,
        ModelSettings? overlay = null);

    /// <summary>Returns null when no embedding model is configured for the owner or the server.</summary>
    Task<EmbeddingModel?> GetEmbeddingModelAsync(Guid ownerId, CancellationToken cancellationToken);

    /// <summary>The chat client of a language slot (<see cref="ModelSlots.Voice"/> for the voice pipeline).</summary>
    Task<IChatClient> GetSlotChatClientAsync(Guid ownerId, string slot, CancellationToken cancellationToken) =>
        GetChatClientAsync(ownerId, slot == ModelSlots.Primary ? ModelPurpose.Chat : ModelPurpose.Background,
            cancellationToken);
}

public sealed record EmbeddingModel(string Name, IEmbeddingGenerator<string, Embedding<float>> Generator);

/// <summary>
/// Routes each purpose to the owner's per-slot provider and model (<see cref="ModelSettings.Effective"/>), wraps it
/// in reasoning-effort, usage and telemetry decorators, and chains the slot's configured fallbacks behind it.
/// </summary>
internal sealed class ChatClientResolver(
    IChatClient codexClient,
    IOwnerSettingsStore settingsStore,
    IIntegrationCredentialStore credentials,
    OpenAiCompatibleClientFactory clientFactory,
    IModelUsageRecorder usage,
    IModelPriceLookup prices,
    ILogger<ChatClientResolver> logger,
    Jarvis.Agents.Learning.MemoryReviewClient? memoryReviewClient = null,
    Jarvis.Application.Learning.ITurnTraceCollector? turn = null,
    ProviderHealthMonitor? health = null,
    Catalog.ModelCatalogService? catalog = null) : IChatClientResolver
{
    private readonly Dictionary<string, IChatClient> _chatClients = [];
    private readonly Dictionary<Guid, EmbeddingModel?> _embeddingModels = [];
    private readonly ModelProviderKeys _keys = new(credentials);
    private readonly ProviderHealthMonitor _health = health ?? new ProviderHealthMonitor();

    public async Task<IChatClient> GetChatClientAsync(Guid ownerId, ModelPurpose purpose,
        CancellationToken cancellationToken, ModelSettings? overlay = null)
    {
        if (purpose == ModelPurpose.MemoryReview)
        {
            // This judge always uses Codex, independently of interactive provider/model preferences.
            var judge = memoryReviewClient?.Client
                ?? throw new InvalidOperationException("The strict Codex memory review client is not registered.");
            judge = new BackgroundPriorityChatClient(judge);
            return new UsageRecordingChatClient(judge, usage, prices, ownerId, UsageProviders.Codex,
                UsagePurposes.Reasoning, logger);
        }
        var ownerSettings = await GetSettingsAsync(ownerId, cancellationToken);
        var settings = overlay is null ? ownerSettings : Merge(ownerSettings, overlay);
        return await GetClientAsync(ownerId, settings, SlotFor(purpose), purpose, cancellationToken);
    }

    public async Task<IChatClient> GetSlotChatClientAsync(Guid ownerId, string slot,
        CancellationToken cancellationToken)
    {
        var settings = await GetSettingsAsync(ownerId, cancellationToken);
        var purpose = slot == ModelSlots.Primary ? ModelPurpose.Chat : ModelPurpose.Background;
        return await GetClientAsync(ownerId, settings, slot, purpose, cancellationToken);
    }

    private async Task<IChatClient> GetClientAsync(Guid ownerId, ModelSettings settings, string slot,
        ModelPurpose purpose, CancellationToken cancellationToken)
    {
        var primary = settings.Effective(slot) ?? new ModelAssignment(ModelProviderIds.Codex, null);
        var chain = new List<ModelAssignment> { primary };
        chain.AddRange(settings.FallbacksFor(slot).Where(item => item != primary));
        if (slot is ModelSlots.Fast or ModelSlots.Voice)
            chain.AddRange(settings.FallbacksFor(ModelSlots.Primary).Where(item => !chain.Contains(item)));
        var cacheKey = string.Join('|', new object[] { ownerId, purpose, slot }
            .Concat(chain.Select(item => $"{item.Provider}:{item.Model}:{item.ReasoningEffort}")));
        if (_chatClients.TryGetValue(cacheKey, out var cached)) return cached;

        var candidates = new List<FallbackChatClient.Candidate>();
        foreach (var assignment in chain)
            if (await BuildAsync(ownerId, assignment, purpose, cancellationToken) is { } built)
                candidates.Add(built);
        if (candidates.Count == 0)
        {
            logger.LogWarning("Owner {OwnerId} selected {Provider} for {Slot} without an API key; using Codex.",
                ownerId, primary.Provider, slot);
            candidates.Add(Wrap(codexClient, UsageProviders.Codex, null, ownerId, purpose));
        }
        var client = candidates.Count == 1
            ? candidates[0].Client
            : new FallbackChatClient(candidates, _health, logger, OnUnavailable);
        _chatClients[cacheKey] = client;
        return client;
    }

    private async Task<FallbackChatClient.Candidate?> BuildAsync(Guid ownerId, ModelAssignment assignment,
        ModelPurpose purpose, CancellationToken cancellationToken)
    {
        IChatClient client;
        string provider;
        if (assignment.Provider == ModelProviderIds.Codex)
        {
            client = assignment.Model is { } codexModel && purpose is not ModelPurpose.Vision
                ? new SelectedModelChatClient(codexClient, codexModel)
                : codexClient;
            provider = UsageProviders.Codex;
        }
        else if (OpenAiCompatibleClientFactory.IsOpenAiCompatible(assignment.Provider) && assignment.Model is { } model &&
                 await _keys.GetAsync(ownerId, assignment.Provider, cancellationToken) is { } apiKey)
        {
            client = clientFactory.CreateChatClient(assignment.Provider, apiKey, model);
            provider = assignment.Provider;
        }
        else return null;

        if ((purpose is ModelPurpose.Chat or ModelPurpose.Reasoning) && assignment.ReasoningEffort is { } effort)
            client = new ReasoningEffortChatClient(client, effort);
        return Wrap(client, provider, assignment.Model, ownerId, purpose);
    }

    private FallbackChatClient.Candidate Wrap(IChatClient client, string provider, string? model, Guid ownerId,
        ModelPurpose purpose)
    {
        // Only the Codex client has process slots to share; other providers must not see the marker.
        if (purpose is ModelPurpose.Background && provider == UsageProviders.Codex)
            client = new BackgroundPriorityChatClient(client);
        client = new UsageRecordingChatClient(client, usage, prices, ownerId, provider, PurposeName(purpose), logger, turn);
        return new FallbackChatClient.Candidate(provider, model, client);
    }

    private void OnUnavailable(string provider, string model, string reason) =>
        catalog?.MarkUnavailable(provider, model, reason);

    public async Task<EmbeddingModel?> GetEmbeddingModelAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        if (_embeddingModels.TryGetValue(ownerId, out var cached)) return cached;
        var settings = await GetSettingsAsync(ownerId, cancellationToken);
        EmbeddingModel? model = null;
        if (settings.Assignment(ModelSlots.Embedding) is { Model: { } embeddingModel } assignment &&
            OpenAiCompatibleClientFactory.IsOpenAiCompatible(assignment.Provider) &&
            await _keys.GetAsync(ownerId, assignment.Provider, cancellationToken) is { } apiKey)
            model = new EmbeddingModel(assignment.Provider + ":" + embeddingModel,
                RecordEmbeddings(clientFactory.CreateEmbeddingGenerator(assignment.Provider, apiKey, embeddingModel),
                    ownerId, embeddingModel, assignment.Provider));
        else if (clientFactory.CreateServerEmbeddingModel() is { } server)
            model = new EmbeddingModel(server.Name,
                RecordEmbeddings(server.Generator, ownerId, ServerModelId(server.Name), UsageProviders.Server));
        _embeddingModels[ownerId] = model;
        return model;
    }

    private static string SlotFor(ModelPurpose purpose) => purpose switch
    {
        ModelPurpose.Background => ModelSlots.Fast,
        _ => ModelSlots.Primary
    };

    private static ModelSettings Merge(ModelSettings owner, ModelSettings overlay) =>
        owner.WithModelOverrides(overlay.ChatModel, overlay.FastModel, overlay.ReasoningEffort);

    private async Task<ModelSettings> GetSettingsAsync(Guid ownerId, CancellationToken cancellationToken) =>
        await settingsStore.GetAsync<ModelSettings>(ownerId, SettingsSections.Models, cancellationToken)
        ?? ModelSettings.Default;

    private UsageRecordingEmbeddingGenerator RecordEmbeddings(
        IEmbeddingGenerator<string, Embedding<float>> generator, Guid ownerId, string model, string provider) =>
        new(generator, usage, prices, ownerId, model, provider, logger);

    private static string ServerModelId(string name) =>
        name.StartsWith("server:", StringComparison.Ordinal) ? name["server:".Length..] : name;

    private static string PurposeName(ModelPurpose purpose) => purpose switch
    {
        ModelPurpose.Chat => UsagePurposes.Chat,
        ModelPurpose.Background => UsagePurposes.Background,
        ModelPurpose.Reasoning => UsagePurposes.Reasoning,
        ModelPurpose.Vision => UsagePurposes.Vision,
        _ => UsagePurposes.Background
    };

    /// <summary>Applies an owner-selected Codex model id without disposing the shared Codex client.</summary>
    private sealed class SelectedModelChatClient(IChatClient inner, string modelId) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            inner.GetResponseAsync(messages, WithModel(options), cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            inner.GetStreamingResponseAsync(messages, WithModel(options), cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType.IsInstanceOfType(this) ? this : inner.GetService(serviceType, serviceKey);

        public void Dispose() { }

        private ChatOptions WithModel(ChatOptions? options)
        {
            options ??= new ChatOptions();
            options.ModelId = modelId;
            return options;
        }
    }

    /// <summary>Marks calls as background work so the Codex process limiter keeps a slot free for chat.</summary>
    private sealed class BackgroundPriorityChatClient(IChatClient inner) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            inner.GetResponseAsync(messages, Mark(options), cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            inner.GetStreamingResponseAsync(messages, Mark(options), cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType.IsInstanceOfType(this) ? this : inner.GetService(serviceType, serviceKey);

        public void Dispose() { }

        private static ChatOptions Mark(ChatOptions? options)
        {
            options ??= new ChatOptions();
            options.AdditionalProperties ??= new AdditionalPropertiesDictionary();
            options.AdditionalProperties[CodexCliChatClient.BackgroundPriorityProperty] = true;
            return options;
        }
    }

    /// <summary>Applies an owner-selected effort without changing the shared provider client's defaults.</summary>
    private sealed class ReasoningEffortChatClient(IChatClient inner, string effort) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            inner.GetResponseAsync(messages, WithEffort(options), cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            inner.GetStreamingResponseAsync(messages, WithEffort(options), cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType.IsInstanceOfType(this) ? this : inner.GetService(serviceType, serviceKey);

        public void Dispose() { }

        private ChatOptions WithEffort(ChatOptions? options)
        {
            options ??= new ChatOptions();
            options.AdditionalProperties ??= new AdditionalPropertiesDictionary();
            options.AdditionalProperties["reasoning_effort"] = effort;
            var originalFactory = options.RawRepresentationFactory;
            options.RawRepresentationFactory = client =>
            {
                var raw = originalFactory?.Invoke(client) as ChatCompletionOptions ?? new ChatCompletionOptions();
#pragma warning disable SCME0001 // OpenRouter accepts reasoning_effort as an extra Chat Completions field.
                raw.Patch.Set("$.reasoning_effort"u8, effort);
#pragma warning restore SCME0001
                return raw;
            };
            return options;
        }
    }
}
