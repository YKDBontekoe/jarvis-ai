using Jarvis.Application.Models;

namespace Jarvis.Application.Settings;

/// <summary>
/// Owner-selected model routing, stored as JSON in the <c>models</c> settings section.
/// <para>
/// Version 2 routes every purpose (<see cref="ModelSlots"/>) to its own provider and model through
/// <see cref="Assignments"/>, with optional ordered <see cref="Fallbacks"/>. Version 1 documents only have the
/// positional fields (one provider, chat/fast/embedding model); they keep working: <see cref="Assignment"/> reads them
/// when no v2 assignment exists, and <see cref="Normalize"/> keeps them in sync with the primary and fast slots so
/// code and stored data that predate v2 see the same choice.
/// </para>
/// </summary>
public sealed record ModelSettings(
    string Provider,
    string? ChatModel = null,
    string? FastModel = null,
    string? ReasoningEffort = null,
    string? EmbeddingModel = null)
{
    public const string Codex = ModelProviderIds.Codex;
    public const string OpenRouter = ModelProviderIds.OpenRouter;
    public const string Vercel = ModelProviderIds.Vercel;

    /// <summary>Secret name of every provider API key in the credential store.</summary>
    public const string OpenRouterKeySecret = "api_key";
    public const string ApiKeySecret = "api_key";

    public const int CurrentVersion = 2;

    public static ModelSettings Default { get; } = new(Codex);

    /// <summary>Providers the legacy single-provider field accepts.</summary>
    public static IReadOnlyList<string> Providers { get; } = [Codex, OpenRouter, Vercel];

    /// <summary>1 for documents saved before per-purpose routing, 2 afterwards.</summary>
    public int Version { get; init; } = 1;

    /// <summary>Per-slot provider and model. Missing slots fall back as described on <see cref="ModelSlots"/>.</summary>
    public IReadOnlyDictionary<string, ModelAssignment>? Assignments { get; init; }

    /// <summary>Ordered alternatives per slot, tried when the assigned provider fails before answering.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<ModelAssignment>>? Fallbacks { get; init; }

    public bool UsesOpenRouter => Assignment(ModelSlots.Primary)?.Provider == OpenRouter;

    /// <summary>An owner embedding model replaces the server's default embedding model.</summary>
    public bool UsesOpenRouterEmbeddings => Assignment(ModelSlots.Embedding) is not null;

    /// <summary>
    /// The explicit choice for a slot, or null when the slot is not configured. Primary always has a value
    /// (Codex with the account default when nothing is set). Callers apply slot fallbacks (fast → primary, voice →
    /// fast → primary) through <see cref="Effective"/>.
    /// </summary>
    public ModelAssignment? Assignment(string slot)
    {
        if (Assignments is not null)
            // Version 2 documents are authoritative; the positional fields only mirror them.
            return Assignments.TryGetValue(slot, out var assigned) ? assigned
                : slot == ModelSlots.Primary ? new ModelAssignment(Codex, null) : null;
        var provider = ModelProviderIds.Normalize(Provider) ?? Codex;
        return slot switch
        {
            ModelSlots.Primary => new ModelAssignment(provider, ChatModel, ReasoningEffort),
            ModelSlots.Fast when FastModel is not null => new ModelAssignment(provider, FastModel),
            // Before v2 an embedding model always meant OpenRouter.
            ModelSlots.Embedding when EmbeddingModel is not null => new ModelAssignment(OpenRouter, EmbeddingModel),
            _ => null
        };
    }

    /// <summary>The assignment a slot actually uses after its fallbacks to other slots.</summary>
    public ModelAssignment? Effective(string slot) => slot switch
    {
        ModelSlots.Fast => Assignment(ModelSlots.Fast) ?? Assignment(ModelSlots.Primary),
        ModelSlots.Voice => Assignment(ModelSlots.Voice) ?? Assignment(ModelSlots.Fast) ?? Assignment(ModelSlots.Primary),
        _ => Assignment(slot)
    };

    public IReadOnlyList<ModelAssignment> FallbacksFor(string slot) =>
        Fallbacks is not null && Fallbacks.TryGetValue(slot, out var list) ? list : [];

    /// <summary>Every provider this configuration routes any slot or fallback to.</summary>
    public IReadOnlySet<string> ReferencedProviders()
    {
        var providers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slot in ModelSlots.All)
        {
            if (Assignment(slot) is { } assignment) providers.Add(assignment.Provider);
            foreach (var fallback in FallbacksFor(slot)) providers.Add(fallback.Provider);
        }
        return providers;
    }

    /// <summary>Returns a version 2 copy with one slot changed (null clears it).</summary>
    public ModelSettings WithAssignment(string slot, ModelAssignment? assignment)
    {
        var map = ToAssignmentMap();
        if (assignment is null) map.Remove(slot);
        else map[slot] = assignment;
        return (this with { Assignments = map, Version = CurrentVersion }).SyncLegacy();
    }

    /// <summary>
    /// Applies an assistant profile's model overrides. A profile changes the model of the primary and fast slots
    /// but keeps their provider, exactly as the single-provider overlay did.
    /// </summary>
    public ModelSettings WithModelOverrides(string? chatModel, string? fastModel, string? reasoningEffort)
    {
        var result = this with
        {
            ChatModel = string.IsNullOrWhiteSpace(chatModel) ? ChatModel : chatModel,
            FastModel = string.IsNullOrWhiteSpace(fastModel) ? FastModel : fastModel,
            ReasoningEffort = string.IsNullOrWhiteSpace(reasoningEffort) ? ReasoningEffort : reasoningEffort
        };
        if (Assignments is null) return result;
        var map = new Dictionary<string, ModelAssignment>(Assignments, StringComparer.Ordinal);
        if (map.TryGetValue(ModelSlots.Primary, out var primary))
            map[ModelSlots.Primary] = primary with
            {
                Model = string.IsNullOrWhiteSpace(chatModel) ? primary.Model : chatModel,
                ReasoningEffort = string.IsNullOrWhiteSpace(reasoningEffort) ? primary.ReasoningEffort : reasoningEffort
            };
        if (!string.IsNullOrWhiteSpace(fastModel))
        {
            var provider = map.TryGetValue(ModelSlots.Fast, out var fast) ? fast.Provider
                : map.TryGetValue(ModelSlots.Primary, out var main) ? main.Provider : Codex;
            map[ModelSlots.Fast] = new ModelAssignment(provider, fastModel);
        }
        return result with { Assignments = map };
    }

    /// <summary>Returns a normalized version 2 copy or throws <see cref="ArgumentException"/> for invalid input.</summary>
    public ModelSettings Normalize()
    {
        var map = new Dictionary<string, ModelAssignment>(StringComparer.Ordinal);
        if (Assignments is null)
        {
            // Legacy request shape: one provider with chat, fast and embedding models.
            var provider = Provider?.Trim().ToLowerInvariant() ?? string.Empty;
            if (!Providers.Contains(provider))
                throw new ArgumentException("Choose codex, vercel or openrouter as the model provider.", nameof(Provider));
            var chat = ModelAssignment.NormalizeModel(ChatModel, nameof(ChatModel));
            var fast = ModelAssignment.NormalizeModel(FastModel, nameof(FastModel));
            var effort = ModelAssignment.NormalizeEffort(ReasoningEffort, nameof(ReasoningEffort));
            var embedding = ModelAssignment.NormalizeModel(EmbeddingModel, nameof(EmbeddingModel));
            if (provider != Codex && chat is null)
                throw new ArgumentException(provider == OpenRouter
                    ? "Choose an OpenRouter chat model, such as anthropic/claude-sonnet-4.5."
                    : "Choose a chat model for the selected provider.", nameof(ChatModel));
            map[ModelSlots.Primary] = new ModelAssignment(provider, chat, effort);
            if (fast is not null) map[ModelSlots.Fast] = new ModelAssignment(provider, fast);
            if (embedding is not null) map[ModelSlots.Embedding] = new ModelAssignment(OpenRouter, embedding);
        }
        else
        {
            foreach (var (rawSlot, assignment) in Assignments)
            {
                var slot = ModelSlots.Normalize(rawSlot)
                           ?? throw new ArgumentException($"Unknown model slot '{rawSlot}'.", nameof(Assignments));
                if (assignment is null) continue;
                map[slot] = assignment.Normalize(slot);
            }
            map.TryAdd(ModelSlots.Primary, new ModelAssignment(Codex, null));
        }

        var fallbacks = new Dictionary<string, IReadOnlyList<ModelAssignment>>(StringComparer.Ordinal);
        foreach (var (rawSlot, list) in Fallbacks ?? new Dictionary<string, IReadOnlyList<ModelAssignment>>())
        {
            var slot = ModelSlots.Normalize(rawSlot)
                       ?? throw new ArgumentException($"Unknown model slot '{rawSlot}'.", nameof(Fallbacks));
            if (list is null || list.Count == 0) continue;
            if (list.Count > 3) throw new ArgumentException("Keep at most three fallbacks per model.", slot);
            var normalized = list.Select(item => item.Normalize(slot)).Distinct().ToArray();
            fallbacks[slot] = normalized;
        }

        return (this with
        {
            Version = CurrentVersion,
            Assignments = map,
            Fallbacks = fallbacks.Count == 0 ? null : fallbacks
        }).SyncLegacy();
    }

    private Dictionary<string, ModelAssignment> ToAssignmentMap()
    {
        var map = new Dictionary<string, ModelAssignment>(StringComparer.Ordinal);
        foreach (var slot in ModelSlots.All)
            if (Assignment(slot) is { } assignment)
                map[slot] = assignment;
        return map;
    }

    /// <summary>Mirrors the primary, fast and embedding slots into the version 1 fields.</summary>
    private ModelSettings SyncLegacy()
    {
        var primary = Assignment(ModelSlots.Primary) ?? new ModelAssignment(Codex, null);
        var fast = Assignment(ModelSlots.Fast);
        var embedding = Assignment(ModelSlots.Embedding);
        return this with
        {
            Provider = primary.Provider,
            ChatModel = primary.Model,
            ReasoningEffort = primary.ReasoningEffort,
            FastModel = fast is not null && fast.Provider == primary.Provider ? fast.Model : null,
            EmbeddingModel = embedding?.Model
        };
    }

    public bool Equals(ModelSettings? other) =>
        other is not null && Provider == other.Provider && ChatModel == other.ChatModel &&
        FastModel == other.FastModel && ReasoningEffort == other.ReasoningEffort &&
        EmbeddingModel == other.EmbeddingModel && Version == other.Version &&
        SameAssignments(Assignments, other.Assignments) && SameFallbacks(Fallbacks, other.Fallbacks);

    public override int GetHashCode() => HashCode.Combine(Provider, ChatModel, FastModel, ReasoningEffort,
        EmbeddingModel, Version, Assignments?.Count ?? -1);

    private static bool SameAssignments(IReadOnlyDictionary<string, ModelAssignment>? left,
        IReadOnlyDictionary<string, ModelAssignment>? right) =>
        (left?.Count ?? 0) == (right?.Count ?? 0) &&
        (left ?? new Dictionary<string, ModelAssignment>()).All(pair =>
            right is not null && right.TryGetValue(pair.Key, out var value) && value == pair.Value);

    private static bool SameFallbacks(IReadOnlyDictionary<string, IReadOnlyList<ModelAssignment>>? left,
        IReadOnlyDictionary<string, IReadOnlyList<ModelAssignment>>? right) =>
        (left?.Count ?? 0) == (right?.Count ?? 0) &&
        (left ?? new Dictionary<string, IReadOnlyList<ModelAssignment>>()).All(pair =>
            right is not null && right.TryGetValue(pair.Key, out var value) && value.SequenceEqual(pair.Value));
}
