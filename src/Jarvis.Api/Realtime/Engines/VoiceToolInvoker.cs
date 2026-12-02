using Jarvis.Api.Security;
using Jarvis.Application.Voice;
using Microsoft.AspNetCore.SignalR;

namespace Jarvis.Api.Realtime.Engines;

/// <summary>
/// Runs a Jarvis tool for any voice engine: approvals, standing grants and execution go through
/// <see cref="VoiceBackendSession"/> exactly like the Codex voice bridge, and successful calls show their companion
/// card in the app.
/// </summary>
public sealed class VoiceToolInvoker(
    VoiceBackendSession backend,
    IServiceScopeFactory scopes,
    IHubContext<JarvisEventsHub> hub,
    ILogger<VoiceToolInvoker> logger)
{
    public async Task<VoiceToolInvocation> InvokeAsync(Guid ownerId, Guid conversationId, string toolName,
        string? argumentsJson, CancellationToken cancellationToken)
    {
        var arguments = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
        var result = await backend.InvokeAsync(ownerId, conversationId, toolName, arguments, cancellationToken);
        if (!result.IsError && !result.ApprovalRequired)
            await PublishCompanionCardAsync(ownerId, conversationId, toolName, arguments, cancellationToken);
        return result;
    }

    public async Task PublishCompanionCardAsync(Guid ownerId, Guid conversationId, string toolName, string arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateOwnerScope(ownerId);
            var companion = scope.ServiceProvider.GetRequiredService<IVoiceCompanionService>();
            if (await companion.CardForToolAsync(ownerId, conversationId, toolName, arguments, cancellationToken)
                is { } card)
                await hub.Clients.Group(JarvisEventsHub.GroupName(conversationId))
                    .SendAsync("voice.card", new { conversationId, card }, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The spoken answer already went out; a missing card only means the owner has to ask again.
            logger.LogDebug(exception, "Could not publish a voice companion card.");
        }
    }
}
