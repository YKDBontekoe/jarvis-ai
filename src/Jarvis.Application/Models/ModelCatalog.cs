namespace Jarvis.Application.Models;

/// <summary>A provider-neutral description of one model, as offered by a provider's live catalog.</summary>
/// <param name="Slots">The <see cref="ModelSlots"/> the model can serve.</param>
/// <param name="Available">False when the provider lists the model but this account cannot use it right now.</param>
public sealed record CatalogModel(
    string Provider,
    string Id,
    string Name,
    string? Description,
    IReadOnlyList<string> Slots,
    IReadOnlyList<string> InputModalities,
    IReadOnlyList<string> OutputModalities,
    int? ContextLength,
    CatalogCapabilities Capabilities,
    IReadOnlyList<CatalogPrice> Pricing,
    bool Available = true,
    string? Unavailable = null,
    DateTimeOffset? Released = null,
    IReadOnlyList<string>? Tags = null)
{
    public bool Serves(string slot) => Slots.Contains(slot);

    public decimal? Price(string kind) => Pricing.FirstOrDefault(price => price.Kind == kind)?.Usd;
}

/// <param name="Streaming">Speech, transcription or realtime over a WebSocket.</param>
public sealed record CatalogCapabilities(
    bool Tools = false,
    bool Vision = false,
    bool Reasoning = false,
    IReadOnlyList<string>? ReasoningEfforts = null,
    bool Streaming = false,
    bool AudioInput = false,
    bool AudioOutput = false)
{
    public IReadOnlyList<string> Efforts => ReasoningEfforts ?? [];
}

/// <summary>One price line in USD for <see cref="Unit"/>.</summary>
/// <param name="Kind">One of <see cref="CatalogPriceKinds"/>.</param>
/// <param name="Unit">One of <see cref="CatalogPriceUnits"/>.</param>
public sealed record CatalogPrice(string Kind, string Unit, decimal Usd);

public static class CatalogPriceKinds
{
    public const string Input = "input";
    public const string Output = "output";
    public const string CachedInput = "cached-input";
    public const string AudioInput = "audio-input";
    public const string AudioOutput = "audio-output";
    public const string Characters = "characters";
    public const string AudioDuration = "audio-duration";
    public const string SessionDuration = "session-duration";
}

public static class CatalogPriceUnits
{
    public const string MillionTokens = "1M tokens";
    public const string MillionCharacters = "1M characters";
    public const string Minute = "minute";
}

/// <summary>A speaker voice a speech or realtime model can use.</summary>
public sealed record CatalogVoice(string Id, string Name, string? Description = null, string? PreviewUrl = null,
    string? Language = null);

/// <summary>Server-side reachability and recent behaviour of one provider.</summary>
public sealed record ProviderHealth(
    string Provider,
    string Status,
    DateTimeOffset? CheckedAt,
    double? LatencyMs,
    int RecentFailures,
    string? LastError,
    DateTimeOffset? OpenUntil = null);

public static class ProviderHealthStatus
{
    public const string Healthy = "healthy";
    public const string Degraded = "degraded";
    public const string Down = "down";
    public const string Unknown = "unknown";
}
