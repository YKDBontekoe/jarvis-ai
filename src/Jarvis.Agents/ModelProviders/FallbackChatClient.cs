using System.ClientModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Jarvis.Agents.ModelProviders;

/// <summary>
/// Tries the configured provider first and the slot's fallbacks after it when a provider fails before answering:
/// a transport error, a timeout, an HTTP 429/5xx, or a refusal such as a revoked key or a model the account cannot
/// use. Once a streamed reply has produced its first update it is never switched, so the user never hears or sees
/// two half answers. Providers whose circuit is open (<see cref="ProviderHealthMonitor"/>) are tried last.
/// </summary>
internal sealed class FallbackChatClient(
    IReadOnlyList<FallbackChatClient.Candidate> candidates,
    ProviderHealthMonitor health,
    ILogger logger,
    Action<string, string, string>? onUnavailable = null) : IChatClient
{
    public sealed record Candidate(string Provider, string? Model, IChatClient Client);

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        Exception? last = null;
        foreach (var candidate in Ordered())
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                var response = await candidate.Client.GetResponseAsync(list, options?.Clone(), cancellationToken);
                health.RecordSuccess(candidate.Provider, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return response;
            }
            catch (Exception exception) when (IsRecoverable(exception, cancellationToken))
            {
                last = exception;
                Fail(candidate, exception);
            }
        }
        throw last ?? new InvalidOperationException("No model provider is configured.");
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        Exception? last = null;
        foreach (var candidate in Ordered())
        {
            var started = Stopwatch.GetTimestamp();
            await using var enumerator = candidate.Client
                .GetStreamingResponseAsync(list, options?.Clone(), cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
            ChatResponseUpdate? first;
            try
            {
                first = await enumerator.MoveNextAsync() ? enumerator.Current : null;
            }
            catch (Exception exception) when (IsRecoverable(exception, cancellationToken))
            {
                last = exception;
                Fail(candidate, exception);
                continue;
            }
            health.RecordSuccess(candidate.Provider, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if (first is null) yield break;
            yield return first;
            while (await enumerator.MoveNextAsync()) yield return enumerator.Current;
            yield break;
        }
        throw last ?? new InvalidOperationException("No model provider is configured.");
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType.IsInstanceOfType(this) ? this : candidates[0].Client.GetService(serviceType, serviceKey);

    public void Dispose() { }

    private IEnumerable<Candidate> Ordered() =>
        candidates.Where(candidate => !health.IsOpen(candidate.Provider))
            .Concat(candidates.Where(candidate => health.IsOpen(candidate.Provider)));

    private void Fail(Candidate candidate, Exception exception)
    {
        health.RecordFailure(candidate.Provider, exception.Message);
        if (candidate.Model is { } model && IsUnavailableModel(exception))
            onUnavailable?.Invoke(candidate.Provider, model, "This account cannot use the model right now.");
        logger.LogWarning(exception, "Model provider {Provider} failed for {Model}; trying the next fallback.",
            candidate.Provider, candidate.Model ?? "default");
    }

    internal static bool IsRecoverable(Exception exception, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested && exception switch
        {
            ClientResultException result => result.Status is 0 or 401 or 402 or 403 or 404 or 408 or 429 or >= 500,
            HttpRequestException or TimeoutException or IOException => true,
            OperationCanceledException => true, // a provider-side timeout, since the caller did not cancel
            _ => false
        };

    private static bool IsUnavailableModel(Exception exception) =>
        exception is ClientResultException { Status: 402 or 403 or 404 } &&
        (exception.Message.Contains("no_providers_available", StringComparison.OrdinalIgnoreCase) ||
         exception.Message.Contains("not have access", StringComparison.OrdinalIgnoreCase) ||
         exception.Message.Contains("not found", StringComparison.OrdinalIgnoreCase));
}
