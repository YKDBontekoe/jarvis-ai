using Jarvis.Agents.ModelProviders;
using Jarvis.Agents.ModelProviders.Catalog;
using Jarvis.Application.Models;
using Jarvis.Application.Settings;
using Jarvis.Application.Speech;
using Jarvis.Application.Usage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jarvis.Agents.Speech;

/// <summary>The owner's realtime speech-to-speech choice, ready to connect.</summary>
public sealed record RealtimeChoice(ModelAssignment Assignment, IRealtimeVoiceProvider Provider);

/// <summary>Builds the speech providers for an owner's tts, stt and realtime slots.</summary>
public sealed class SpeechResolver(
    IOwnerSettingsStore settings,
    ModelProviderKeys keys,
    ModelProviderEndpoints endpoints,
    ModelCatalogService catalog,
    IHttpClientFactory httpFactory,
    IModelUsageRecorder usage,
    ILogger<SpeechResolver> logger)
{
    public const string HttpClientName = "jarvis-speech";

    public async Task<ModelSettings> GetSettingsAsync(Guid ownerId, CancellationToken cancellationToken) =>
        await settings.GetAsync<ModelSettings>(ownerId, SettingsSections.Models, cancellationToken)
        ?? ModelSettings.Default;

    public async Task<ISpeechSynthesizer?> GetSynthesizerAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var assignment = (await GetSettingsAsync(ownerId, cancellationToken)).Assignment(ModelSlots.TextToSpeech);
        return assignment is null ? null : await CreateSynthesizerAsync(ownerId, assignment, cancellationToken);
    }

    public async Task<ISpeechSynthesizer?> CreateSynthesizerAsync(Guid ownerId, ModelAssignment assignment,
        CancellationToken cancellationToken)
    {
        if (assignment.Model is not { } model ||
            await keys.GetAsync(ownerId, assignment.Provider, cancellationToken) is not { } key) return null;
        var http = httpFactory.CreateClient(HttpClientName);
        return assignment.Provider switch
        {
            ModelProviderIds.Vercel => new GatewaySpeechSynthesizer(http, endpoints, key, model, assignment.Voice),
            ModelProviderIds.ElevenLabs => new ElevenLabsSpeechSynthesizer(http, endpoints, key, model, assignment.Voice),
            ModelProviderIds.OpenRouter => new OpenRouterSpeech(http, endpoints, key, model, assignment.Voice),
            _ => null
        };
    }

    public async Task<ISpeechTranscriber?> GetTranscriberAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var assignment = (await GetSettingsAsync(ownerId, cancellationToken)).Assignment(ModelSlots.SpeechToText);
        return assignment is null ? null : await CreateTranscriberAsync(ownerId, assignment, cancellationToken);
    }

    public async Task<ISpeechTranscriber?> CreateTranscriberAsync(Guid ownerId, ModelAssignment assignment,
        CancellationToken cancellationToken)
    {
        if (assignment.Model is not { } model ||
            await keys.GetAsync(ownerId, assignment.Provider, cancellationToken) is not { } key) return null;
        var http = httpFactory.CreateClient(HttpClientName);
        switch (assignment.Provider)
        {
            case ModelProviderIds.Vercel:
                var streaming = false;
                try
                {
                    streaming = (await catalog.FindAsync(ModelProviderIds.Vercel, model, null, cancellationToken))
                        ?.Capabilities.Streaming == true;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogDebug(exception, "Could not read the gateway catalog; treating {Model} as batch.", model);
                }
                return new GatewaySpeechTranscriber(http, endpoints, key, model, streaming);
            case ModelProviderIds.ElevenLabs:
                return new ElevenLabsSpeechTranscriber(http, endpoints, key, model);
            case ModelProviderIds.OpenRouter:
                return new OpenRouterSpeech(http, endpoints, key, model, null);
            default:
                return null;
        }
    }

    /// <summary>The realtime slot when it routes to a native realtime provider (not Codex).</summary>
    public async Task<RealtimeChoice?> GetRealtimeAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var assignment = (await GetSettingsAsync(ownerId, cancellationToken)).Assignment(ModelSlots.Realtime);
        if (assignment is not { Provider: ModelProviderIds.Vercel, Model: { } model }) return null;
        return await keys.GetAsync(ownerId, assignment.Provider, cancellationToken) is { } key
            ? new RealtimeChoice(assignment, new GatewayRealtimeProvider(endpoints, key, model))
            : null;
    }

    /// <summary>Records a speech call and its estimated cost from the provider's list price.</summary>
    public async Task RecordAsync(Guid ownerId, string provider, string model, string purpose, int characters,
        double audioSeconds, TimeSpan duration, string outcome)
    {
        decimal? cost = null;
        try
        {
            if (!catalog.NeedsKeyForCatalog(provider) &&
                await catalog.FindAsync(provider, model, null, CancellationToken.None) is { } entry)
            {
                if (entry.Price(CatalogPriceKinds.Characters) is { } perMillionCharacters && characters > 0)
                    cost = perMillionCharacters * characters / 1_000_000m;
                else if (entry.Price(CatalogPriceKinds.AudioDuration) is { } perMinute && audioSeconds > 0)
                    cost = perMinute * (decimal)audioSeconds / 60m;
                else if (entry.Price(CatalogPriceKinds.SessionDuration) is { } sessionPerMinute && audioSeconds > 0)
                    cost = sessionPerMinute * (decimal)audioSeconds / 60m;
            }
            await usage.RecordAsync(new ModelUsageDraft(ownerId, provider, purpose, model, characters, 0, 0, 0,
                cost is null ? null : decimal.Round(cost.Value, 6),
                (int)Math.Clamp(duration.TotalMilliseconds, 0, int.MaxValue), outcome, 0), CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "Could not record speech usage for {Model}.", model);
        }
    }
}

public static class SpeechServiceCollectionExtensions
{
    public static IServiceCollection AddJarvisSpeech(this IServiceCollection services)
    {
        services.AddHttpClient(SpeechResolver.HttpClientName, client => client.Timeout = TimeSpan.FromMinutes(2));
        services.AddScoped<SpeechResolver>();
        return services;
    }
}
