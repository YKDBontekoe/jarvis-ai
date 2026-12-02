using System.Runtime.CompilerServices;
using System.Text.Json;
using Jarvis.Agents;
using Microsoft.Extensions.AI;

namespace Jarvis.Api.Realtime.Engines;

/// <summary>
/// Holds every tool call of a turn until the turn is confirmed. A speculative answer may therefore stream text
/// while the user is still finishing, but it can never act: a tool call waits here, and if the speculation is
/// discarded the wait is cancelled and the tool never runs.
/// </summary>
public sealed class ToolGate
{
    private readonly TaskCompletionSource _confirmed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsConfirmed => _confirmed.Task.IsCompletedSuccessfully;

    /// <summary>Raised when a tool call starts (after confirmation), so the engine can fill a long silence.</summary>
    public event Action<string>? ToolStarted;

    public void Confirm() => _confirmed.TrySetResult();

    public Task WaitAsync(CancellationToken cancellationToken) => _confirmed.Task.WaitAsync(cancellationToken);

    internal void OnToolStarted(string name) => ToolStarted?.Invoke(name);
}

/// <summary>The language-model step of the voice pipeline: history and the user's words in, reply text out.</summary>
public interface IVoiceTurnModel
{
    IAsyncEnumerable<string> StreamReplyAsync(IReadOnlyList<ChatMessage> history, string userText, ToolGate gate,
        CancellationToken cancellationToken);
}

/// <summary>
/// Streams a reply from the owner's voice model with Jarvis' voice instructions and tools. Tools run through
/// <see cref="VoiceToolInvoker"/>, so approvals and standing grants behave as in every other voice engine.
/// </summary>
internal sealed class ChatVoiceTurnModel(
    IChatClient client,
    string instructions,
    IReadOnlyList<VoiceToolDescriptor> tools,
    VoiceToolInvoker invoker,
    Guid ownerId,
    Guid conversationId) : IVoiceTurnModel
{
    private const string SpokenStyle =
        "\n\nYou are speaking aloud in a live conversation. Answer in short, natural spoken sentences. No markdown, " +
        "lists, tables, code, URLs or emoji. Start with the answer itself.";

    public async IAsyncEnumerable<string> StreamReplyAsync(IReadOnlyList<ChatMessage> history, string userText,
        ToolGate gate, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var messages = new List<ChatMessage>(history.Count + 2) { new(ChatRole.System, instructions + SpokenStyle) };
        messages.AddRange(history);
        messages.Add(new ChatMessage(ChatRole.User, userText));
        var functions = tools.Select(tool => (AITool)new GatedVoiceTool(tool, gate, invoker, ownerId, conversationId))
            .ToList();
        using var invoking = new FunctionInvokingChatClient(client) { MaximumIterationsPerRequest = 6 };
        var options = new ChatOptions { Tools = functions.Count == 0 ? null : functions, MaxOutputTokens = 600 };
        await foreach (var update in invoking.GetStreamingResponseAsync(messages, options, cancellationToken))
            if (!string.IsNullOrEmpty(update.Text))
                yield return update.Text;
    }

    private sealed class GatedVoiceTool(VoiceToolDescriptor descriptor, ToolGate gate, VoiceToolInvoker invoker,
        Guid ownerId, Guid conversationId) : AIFunction
    {
        public override string Name => descriptor.Name;
        public override string Description => descriptor.Description;
        public override JsonElement JsonSchema => descriptor.InputSchema;

        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments,
            CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            gate.OnToolStarted(descriptor.Name);
            var json = JsonSerializer.Serialize(arguments.ToDictionary(pair => pair.Key, pair => pair.Value));
            var result = await invoker.InvokeAsync(ownerId, conversationId, descriptor.Name, json, cancellationToken);
            return result.ApprovalRequired ? VoiceTools.ApprovalNeeded : result.Result;
        }
    }
}
