using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Jarvis.Application.Models;
using Jarvis.Application.Usage;
using Microsoft.Extensions.Logging;

namespace Jarvis.Agents.ModelProviders.Catalog;

/// <summary>Filters for one catalog listing.</summary>
/// <param name="Capabilities">Any of tools, vision, reasoning, streaming, free.</param>
/// <param name="Sort">name (default), price, context or newest.</param>
public sealed record CatalogQuery(string Slot, string? Provider = null, string? Search = null,
    IReadOnlyList<string>? Capabilities = null, string? Sort = null, int Limit = 200);

public sealed record CatalogListing(IReadOnlyList<CatalogModel> Models, int Total,
    IReadOnlyList<CatalogProviderError> Errors);

public sealed record CatalogProviderError(string Provider, string Message);

/// <summary>Why a model cannot serve a slot, or null when it can.</summary>
public static class ModelCompatibility
{
    public static string? Check(string slot, CatalogModel model)
    {
        if (!model.Serves(slot))
            return $"{model.Name} is not {Article(Describe(slot))} {Describe(slot)} model.";
        if (slot is ModelSlots.Primary or ModelSlots.Voice && model.Provider != ModelProviderIds.Codex &&
            !model.Capabilities.Tools)
            return $"{model.Name} cannot call tools, which Jarvis needs for this model.";
        if (!model.Available)
            return model.Unavailable ?? $"{model.Name} is not available right now.";
        return null;
    }

    private static string Article(string word) => "aeiou".Contains(char.ToLowerInvariant(word[0])) ? "an" : "a";

    public static string Describe(string slot) => slot switch
    {
        ModelSlots.Primary => "chat",
        ModelSlots.Fast => "fast chat",
        ModelSlots.Embedding => "embedding",
        ModelSlots.SpeechToText => "speech-to-text",
        ModelSlots.TextToSpeech => "text-to-speech",
        ModelSlots.Realtime => "realtime speech-to-speech",
        ModelSlots.Voice => "voice conversation",
        _ => slot
    };
}

/// <summary>
/// Caches every provider's live catalog (10 minutes, served stale while one background refresh runs) and answers
/// purpose-filtered listings, compatibility checks and list prices.
/// </summary>
public sealed class ModelCatalogService(
    IEnumerable<IModelCatalogSource> sources,
    ProviderHealthMonitor health,
    ILogger<ModelCatalogService> logger,
    TimeProvider? clock = null) : IModelPriceLookup
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly IReadOnlyDictionary<string, IModelCatalogSource> _sources =
        sources.ToDictionary(source => source.Provider, StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);

    private sealed class CacheEntry
    {
        public IReadOnlyList<CatalogModel> Models = [];
        public DateTimeOffset FetchedAt;
        public Task? Refresh;
        public readonly SemaphoreSlim Gate = new(1, 1);
    }

    public IReadOnlyCollection<string> Providers => _sources.Keys.ToArray();

    public bool NeedsKeyForCatalog(string provider) =>
        _sources.TryGetValue(provider, out var source) && source.CatalogNeedsKey;

    public async Task<IReadOnlyList<CatalogModel>> GetProviderAsync(string provider, string? apiKey,
        CancellationToken cancellationToken)
    {
        if (!_sources.TryGetValue(provider, out var source)) return [];
        if (source.CatalogNeedsKey && apiKey is null) return [];
        var entry = _cache.GetOrAdd(CacheKey(source, apiKey), _ => new CacheEntry());
        var now = _clock.GetUtcNow();
        if (entry.FetchedAt != default)
        {
            if (now - entry.FetchedAt > Lifetime && entry.Refresh is null)
                lock (entry)
                    entry.Refresh ??= RefreshInBackgroundAsync(source, apiKey, entry);
            return entry.Models;
        }
        await entry.Gate.WaitAsync(cancellationToken);
        try
        {
            if (entry.FetchedAt != default) return entry.Models;
            await FetchIntoAsync(source, apiKey, entry, cancellationToken);
            return entry.Models;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public async Task<CatalogListing> QueryAsync(CatalogQuery query, Func<string, Task<string?>> keyFor,
        CancellationToken cancellationToken)
    {
        var providers = query.Provider is { } only ? [only] : _sources.Keys.ToArray();
        var models = new List<CatalogModel>();
        var errors = new List<CatalogProviderError>();
        foreach (var provider in providers.Where(provider => ModelProviderIds.Serves(provider, query.Slot)))
        {
            try
            {
                var key = await keyFor(provider);
                models.AddRange(await GetProviderAsync(provider, key, cancellationToken));
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException
                                                  or System.Text.Json.JsonException
                                              && !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not load the {Provider} model catalog.", provider);
                errors.Add(new CatalogProviderError(provider,
                    $"{ModelProviderIds.DisplayName(provider)}'s model list is temporarily unavailable."));
            }
        }

        IEnumerable<CatalogModel> filtered = models.Where(model => model.Serves(query.Slot));
        // Chat-type slots hide models that cannot call tools: Jarvis cannot run its agent on them.
        if (query.Slot is ModelSlots.Primary or ModelSlots.Voice)
            filtered = filtered.Where(model => model.Provider == ModelProviderIds.Codex || model.Capabilities.Tools);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var terms = query.Search.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            filtered = filtered.Where(model => terms.All(term =>
                model.Id.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                model.Name.Contains(term, StringComparison.OrdinalIgnoreCase)));
        }
        foreach (var capability in query.Capabilities ?? [])
            filtered = capability.ToLowerInvariant() switch
            {
                "tools" => filtered.Where(model => model.Capabilities.Tools),
                "vision" => filtered.Where(model => model.Capabilities.Vision),
                "reasoning" => filtered.Where(model => model.Capabilities.Reasoning),
                "streaming" => filtered.Where(model => model.Capabilities.Streaming),
                "free" => filtered.Where(IsFree),
                _ => filtered
            };
        var list = filtered.ToList();
        var sorted = (query.Sort?.ToLowerInvariant() switch
        {
            "price" => list.OrderBy(model => SortPrice(model) ?? decimal.MaxValue),
            "context" => list.OrderByDescending(model => model.ContextLength ?? 0),
            "newest" => list.OrderByDescending(model => model.Released ?? DateTimeOffset.MinValue),
            _ => list.OrderBy(model => model.Name, StringComparer.OrdinalIgnoreCase)
        }).ThenByDescending(model => model.Available).ToArray();
        // Available models first, keeping the chosen order within each group.
        var ordered = sorted.Where(model => model.Available).Concat(sorted.Where(model => !model.Available)).ToArray();
        return new CatalogListing(ordered.Take(Math.Clamp(query.Limit, 1, 500)).ToArray(), ordered.Length, errors);
    }

    public async Task<CatalogModel?> FindAsync(string provider, string modelId, string? apiKey,
        CancellationToken cancellationToken) =>
        (await GetProviderAsync(provider, apiKey, cancellationToken))
        .FirstOrDefault(model => model.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase));

    public async Task<IReadOnlyList<CatalogVoice>> VoicesAsync(string provider, string model, string? apiKey,
        CancellationToken cancellationToken) =>
        _sources.TryGetValue(provider, out var source)
            ? await source.ListVoicesAsync(model, apiKey, cancellationToken)
            : [];

    /// <summary>Marks a model as unusable for this account (for example a paid model on a free plan).</summary>
    public void MarkUnavailable(string provider, string modelId, string reason)
    {
        foreach (var (key, entry) in _cache)
        {
            if (!key.StartsWith(provider + ":", StringComparison.Ordinal)) continue;
            entry.Models = entry.Models.Select(model =>
                model.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase)
                    ? model with { Available = false, Unavailable = reason }
                    : model).ToArray();
        }
    }

    public Task<TokenPrice?> GetOpenRouterPriceAsync(string modelId, CancellationToken cancellationToken) =>
        GetPriceAsync(ModelProviderIds.OpenRouter, modelId, cancellationToken);

    public async Task<TokenPrice?> GetPriceAsync(string provider, string modelId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(modelId) || NeedsKeyForCatalog(provider)) return null;
        try
        {
            var model = await FindAsync(provider, modelId, null, cancellationToken);
            var input = model?.Price(CatalogPriceKinds.Input);
            var output = model?.Price(CatalogPriceKinds.Output);
            return input is null && output is null ? null : new TokenPrice(input, output);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    private static bool IsFree(CatalogModel model) =>
        model.Pricing.Count > 0 && model.Pricing.All(price => price.Usd == 0);

    private static decimal? SortPrice(CatalogModel model) =>
        model.Price(CatalogPriceKinds.Input) ?? model.Price(CatalogPriceKinds.Characters) ??
        model.Price(CatalogPriceKinds.AudioDuration) ?? model.Price(CatalogPriceKinds.SessionDuration) ??
        model.Price(CatalogPriceKinds.AudioInput);

    private async Task RefreshInBackgroundAsync(IModelCatalogSource source, string? apiKey, CacheEntry entry)
    {
        try
        {
            await entry.Gate.WaitAsync();
            try { await FetchIntoAsync(source, apiKey, entry, CancellationToken.None); }
            finally { entry.Gate.Release(); }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not refresh the {Provider} model catalog; serving the cached list.",
                source.Provider);
        }
        finally
        {
            lock (entry) entry.Refresh = null;
        }
    }

    private async Task FetchIntoAsync(IModelCatalogSource source, string? apiKey, CacheEntry entry,
        CancellationToken cancellationToken)
    {
        var started = _clock.GetTimestamp();
        try
        {
            var models = await source.FetchAsync(apiKey, cancellationToken);
            entry.Models = models;
            entry.FetchedAt = _clock.GetUtcNow();
            health.RecordSuccess(source.Provider, _clock.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception exception) when (exception is not OperationCanceledException ||
                                          !cancellationToken.IsCancellationRequested)
        {
            health.RecordFailure(source.Provider, exception.Message);
            throw;
        }
    }

    private static string CacheKey(IModelCatalogSource source, string? apiKey) =>
        source.CatalogNeedsKey && apiKey is not null
            ? source.Provider + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)))[..16]
            : source.Provider + ":";
}
