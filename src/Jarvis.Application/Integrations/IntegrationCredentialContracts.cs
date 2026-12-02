namespace Jarvis.Application.Integrations;

public sealed record IntegrationCredentialStatus(string Provider, IReadOnlyList<string> SecretNames,
    DateTimeOffset UpdatedAt);

public static class IntegrationCredentialProviders
{
    public const string ReservedPrefix = "jarvis-";
    public const string UserMcpPrefix = "jarvis-mcp-";
    public const string OpenRouter = "jarvis-model-openrouter";
    public const string VercelAiGateway = "jarvis-model-vercel";
    public const string ElevenLabs = "jarvis-model-elevenlabs";

    /// <summary>The credential-store provider that holds a model provider's API key, or null for keyless ones.</summary>
    public static string? ForModelProvider(string provider) => provider switch
    {
        Jarvis.Application.Models.ModelProviderIds.OpenRouter => OpenRouter,
        Jarvis.Application.Models.ModelProviderIds.Vercel => VercelAiGateway,
        Jarvis.Application.Models.ModelProviderIds.ElevenLabs => ElevenLabs,
        _ => null
    };
    public const string ChannelPrefix = "jarvis-channel-";
    public const string RemoteAgentPrefix = "jarvis-agent-";
    public const string UserMcpConfigSecret = "server_config";
    public const string UserMcpTokenSecret = "token";

    /// <summary>What a self-built server saved between runs, such as a login session. Never a declared key.</summary>
    public const string UserMcpStateSecret = "server_state";

    public static bool IsUserMcpManaged(string? provider) =>
        !string.IsNullOrEmpty(provider) &&
        provider.StartsWith(UserMcpPrefix, StringComparison.Ordinal);

    public static bool IsUserMcpServerId(string? provider) =>
        IsUserMcpManaged(provider) && Guid.TryParseExact(provider![UserMcpPrefix.Length..], "N", out _);

    /// <summary>Providers whose secrets belong to a Jarvis feature screen rather than the generic credential API.</summary>
    public static bool IsSystemManaged(string? provider) =>
        IsReserved(provider) && !IsUserMcpManaged(provider);

    public static bool IsReserved(string? provider) =>
        !string.IsNullOrEmpty(provider) &&
        provider.StartsWith(ReservedPrefix, StringComparison.Ordinal);

    public static bool IsUserMcpTokenSecret(string? secretName) =>
        string.Equals(secretName, UserMcpTokenSecret, StringComparison.Ordinal);

    public const string PackPrefix = "jarvis-pack-";

    public static bool IsPackProvider(string? provider) =>
        !string.IsNullOrEmpty(provider) &&
        provider.StartsWith(PackPrefix, StringComparison.Ordinal);

    public static string? PackId(string? provider) =>
        IsPackProvider(provider) ? provider![PackPrefix.Length..] : null;

    /// <summary>Providers a chat secret field may write: host slugs, user MCP servers, and integration packs.</summary>
    public static bool AllowsChatSecret(string? provider) =>
        !string.IsNullOrEmpty(provider) &&
        (!IsReserved(provider) || IsUserMcpManaged(provider) || IsPackProvider(provider));
}

public interface IIntegrationCredentialStore
{
    Task<IReadOnlyList<IntegrationCredentialStatus>> ListAsync(Guid ownerId, CancellationToken cancellationToken);
    Task<IntegrationCredentialStatus?> GetStatusAsync(Guid ownerId, string provider, CancellationToken cancellationToken);
    Task SaveAsync(Guid ownerId, string provider, IReadOnlyDictionary<string, string> secrets,
        CancellationToken cancellationToken);
    Task SaveSecretAsync(Guid ownerId, string provider, string secretName, string value,
        CancellationToken cancellationToken);
    Task<bool> DeleteSecretAsync(Guid ownerId, string provider, string secretName,
        CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<string, string>?> GetSecretsAsync(Guid ownerId, string provider,
        CancellationToken cancellationToken);
    Task<bool> DeleteAsync(Guid ownerId, string provider, CancellationToken cancellationToken);
}
