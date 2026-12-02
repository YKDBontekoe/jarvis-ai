using Jarvis.Application.Integrations;
using Jarvis.Application.Models;
using Jarvis.Application.Settings;
using Microsoft.Extensions.Configuration;

namespace Jarvis.Agents.ModelProviders;

/// <summary>Where each provider is reached. Every base URL can be overridden for tests and self-hosted proxies.</summary>
public sealed class ModelProviderEndpoints(IConfiguration configuration)
{
    /// <summary>Vercel AI Gateway origin, e.g. https://ai-gateway.vercel.sh.</summary>
    public Uri VercelOrigin { get; } = new((configuration["AiGateway:BaseUrl"] ?? "https://ai-gateway.vercel.sh")
        .TrimEnd('/') + "/");

    /// <summary>OpenAI-compatible chat, embeddings and the model catalog.</summary>
    public Uri VercelOpenAi => new(VercelOrigin, "v1/");

    /// <summary>The gateway's own speech, transcription and realtime routes (AI SDK specification v4).</summary>
    public Uri VercelAi => new(VercelOrigin, "v4/ai/");

    public Uri OpenRouter { get; } = new((configuration["OpenRouter:BaseUrl"] ?? "https://openrouter.ai/api/v1")
        .TrimEnd('/') + "/");

    public Uri ElevenLabs { get; } = new((configuration["ElevenLabs:BaseUrl"] ?? "https://api.elevenlabs.io")
        .TrimEnd('/') + "/");

    /// <summary>The WebSocket form of an http(s) URL.</summary>
    public static Uri ToWebSocket(Uri uri)
    {
        var builder = new UriBuilder(uri) { Scheme = uri.Scheme == Uri.UriSchemeHttp ? "ws" : "wss" };
        if (builder.Port == 80 && uri.Scheme == Uri.UriSchemeHttp || builder.Port == 443) builder.Port = -1;
        return builder.Uri;
    }
}

/// <summary>Reads and writes owner API keys for model providers in the encrypted credential store.</summary>
public sealed class ModelProviderKeys(IIntegrationCredentialStore credentials)
{
    public async Task<string?> GetAsync(Guid ownerId, string provider, CancellationToken cancellationToken)
    {
        if (IntegrationCredentialProviders.ForModelProvider(provider) is not { } store) return null;
        var secrets = await credentials.GetSecretsAsync(ownerId, store, cancellationToken);
        return secrets is not null && secrets.TryGetValue(ModelSettings.ApiKeySecret, out var key) &&
               !string.IsNullOrWhiteSpace(key)
            ? key
            : null;
    }

    public async Task<bool> IsConfiguredAsync(Guid ownerId, string provider, CancellationToken cancellationToken)
    {
        if (!ModelProviderIds.NeedsKey(provider)) return true;
        if (IntegrationCredentialProviders.ForModelProvider(provider) is not { } store) return false;
        return (await credentials.GetStatusAsync(ownerId, store, cancellationToken))
               ?.SecretNames.Contains(ModelSettings.ApiKeySecret) == true;
    }

    public async Task<IReadOnlyDictionary<string, bool>> ConfiguredAsync(Guid ownerId,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var provider in ModelProviderIds.All)
            result[provider] = await IsConfiguredAsync(ownerId, provider, cancellationToken);
        return result;
    }

    public Task SaveAsync(Guid ownerId, string provider, string key, CancellationToken cancellationToken) =>
        credentials.SaveSecretAsync(ownerId, IntegrationCredentialProviders.ForModelProvider(provider)
                ?? throw new ArgumentException($"{provider} does not use an API key.", nameof(provider)),
            ModelSettings.ApiKeySecret, key, cancellationToken);

    public async Task<bool> DeleteAsync(Guid ownerId, string provider, CancellationToken cancellationToken) =>
        IntegrationCredentialProviders.ForModelProvider(provider) is { } store &&
        await credentials.DeleteAsync(ownerId, store, cancellationToken);

    /// <summary>Accepts printable keys without whitespace; the provider itself decides whether the key is valid.</summary>
    public static string? Validate(string? value)
    {
        var key = value?.Trim();
        return string.IsNullOrEmpty(key) || key.Length > 400 || key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            ? null
            : key;
    }
}
