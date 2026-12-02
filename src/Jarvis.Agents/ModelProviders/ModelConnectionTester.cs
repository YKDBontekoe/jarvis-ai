using System.Diagnostics;
using Microsoft.Extensions.AI;

namespace Jarvis.Agents.ModelProviders;

public sealed record ModelConnectionTest(bool Ok, string Provider, string? Model, long LatencyMs, string? Error,
    string? Slot = null, long? FirstByteMs = null, string? Detail = null);

/// <summary>Short live checks that a configured model answers, used by Settings' "Test" buttons.</summary>
public static class ModelConnectionTester
{
    public static async Task<ModelConnectionTest> TestChatAsync(IChatClient client, string provider, string? model,
        CancellationToken cancellationToken, string? slot = null)
    {
        var started = Stopwatch.GetTimestamp();
        long? firstByte = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var text = new System.Text.StringBuilder();
            string? modelId = null;
            await foreach (var update in client.GetStreamingResponseAsync(
                               [new ChatMessage(ChatRole.User, "Reply with the single word OK.")],
                               // Reasoning models spend output tokens thinking first; a tiny cap would leave no visible reply.
                               new ChatOptions { MaxOutputTokens = 1024 }, timeout.Token))
            {
                if (firstByte is null && !string.IsNullOrEmpty(update.Text))
                    firstByte = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                text.Append(update.Text);
                modelId ??= update.ModelId;
            }
            var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return text.Length == 0
                ? new ModelConnectionTest(false, provider, modelId ?? model, elapsed, "The model returned no text.", slot)
                : new ModelConnectionTest(true, provider, modelId ?? model, elapsed, null, slot, firstByte);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return Failed(provider, model, started, exception, slot);
        }
    }

    public static ModelConnectionTest Failed(string provider, string? model, long started, Exception exception,
        string? slot = null)
    {
        var message = exception is OperationCanceledException
            ? "The model did not answer in time."
            : exception.Message;
        return new ModelConnectionTest(false, provider, model, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            message.Length > 300 ? message[..300] : message, slot);
    }
}
