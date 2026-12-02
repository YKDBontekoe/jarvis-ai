using System.Text.Json;
using System.Threading.Channels;
using Jarvis.Agents.Speech;
using Jarvis.Agents.Voice;
using Jarvis.Application.Settings;
using Jarvis.Application.Speech;

namespace Jarvis.Api.Realtime.Engines;

/// <summary>
/// A single native speech-to-speech model (for example <c>openai/gpt-realtime-2</c> or ElevenLabs Realtime through
/// Vercel AI Gateway). The model hears the microphone directly and answers with audio; Jarvis supplies the
/// instructions and tools, runs tool calls through <see cref="VoiceToolInvoker"/> (approvals included) and stops
/// playback the moment the provider reports the user speaking over the reply.
/// </summary>
internal sealed class NativeRealtimeVoiceEngine(
    IRealtimeVoiceProvider provider,
    string model,
    VoiceToolInvoker tools,
    ILogger logger) : VoiceEngineBase
{
    private const int BatchSamples = VoicePcm.Rate / 10; // 100 ms per append keeps frames small and overhead low
    private readonly Channel<short[]> _microphone = Channel.CreateBounded<short[]>(
        new BoundedChannelOptions(50) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private IRealtimeVoiceConnection? _connection;
    private VoiceEngineContext? _context;
    private int _epoch;
    private bool _responding;
    private string? _currentItem;
    private double? _responseAudioStartedAt;
    private string _assistantText = "";
    private VoiceTurnTimeline? _timeline;

    public override string Name => VoiceEngines.NativeRealtime;
    public override string Description => "realtime:" + model;

    public override async Task StartAsync(VoiceEngineContext context, CancellationToken cancellationToken)
    {
        _context = context;
        _connection = await provider.ConnectAsync(cancellationToken);
        var toolDefinitions = context.Tools.Select(tool => new RealtimeTool(tool.Name, tool.Description,
            tool.InputSchema)).ToArray();
        await _connection.ConfigureAsync(new RealtimeSessionConfig(context.Instructions, context.Voice,
            toolDefinitions, VoicePcm.Rate, GatewayRealtimeProvider.TurnDetectionFor(model)), cancellationToken);
        _ = Task.Run(SendMicrophoneAsync);
        _ = Task.Run(ReadEventsAsync);
    }

    public override void PushMicrophone(ReadOnlySpan<short> pcm24, double capturedAt) =>
        _microphone.Writer.TryWrite(pcm24.ToArray());

    /// <summary>A realtime model only speaks its own replies; the room shows the notice as a caption instead.</summary>
    public override Task SpeakNoticeAsync(string text, CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task SendMicrophoneAsync()
    {
        var batch = new List<short>(BatchSamples * 2);
        try
        {
            await foreach (var frame in _microphone.Reader.ReadAllAsync(Lifetime.Token))
            {
                batch.AddRange(frame);
                if (batch.Count < BatchSamples) continue;
                await _connection!.AppendAudioAsync(VoicePcm.ToBytes(batch.ToArray()), Lifetime.Token);
                batch.Clear();
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException) { }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not stream microphone audio to the realtime model.");
            Complete("The realtime voice connection was lost.");
        }
    }

    private async Task ReadEventsAsync()
    {
        try
        {
            await foreach (var evt in _connection!.ReadEventsAsync(Lifetime.Token))
                await HandleAsync(evt);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException) { }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "The realtime voice session failed.");
            Complete("The realtime voice connection was lost.");
        }
    }

    private async Task HandleAsync(RealtimeEvent evt)
    {
        switch (evt.Type)
        {
            case RealtimeEventTypes.SpeechStarted when _responding || _currentItem is not null:
                // Barge-in: the provider heard the user over the reply. Stop playback first, then tell the model how
                // much of its reply was actually heard so its context stays honest.
                var detected = Now();
                var newEpoch = ++_epoch;
                Emit(new VoiceEngineEvent.Interrupted(newEpoch, detected));
                if (_responding) await _connection!.CancelResponseAsync(Lifetime.Token);
                if (_currentItem is { } item && _responseAudioStartedAt is { } started)
                    await _connection!.TruncateAsync(item, (int)((detected - started) * 1000), Lifetime.Token);
                if (_assistantText.Length > 0)
                    Emit(new VoiceEngineEvent.AssistantTranscript(_assistantText, true, WasInterrupted: true));
                ResetReply();
                break;
            case RealtimeEventTypes.SpeechStopped:
                _timeline = new VoiceTurnTimeline(Name, _epoch + 1) { SpeechEndAt = Now() };
                break;
            case RealtimeEventTypes.InputTranscript when !string.IsNullOrWhiteSpace(evt.Transcript):
                Emit(new VoiceEngineEvent.UserTranscript(evt.Transcript!.Trim(), true));
                break;
            case RealtimeEventTypes.ResponseCreated:
                _responding = true;
                _epoch++;
                var timeline = _timeline ?? new VoiceTurnTimeline(Name, _epoch) { SpeechEndAt = Now() };
                timeline.CommittedAt ??= Now();
                _timeline = null;
                Emit(new VoiceEngineEvent.TurnStarted(_epoch, timeline));
                break;
            case RealtimeEventTypes.AudioDelta when evt.Delta is { Length: > 0 } delta:
                _currentItem ??= evt.ItemId;
                _responseAudioStartedAt ??= Now();
                try
                {
                    Emit(new VoiceEngineEvent.AssistantAudio(VoicePcm.ToInt16(Convert.FromBase64String(delta)), _epoch));
                }
                catch (FormatException) { }
                break;
            case RealtimeEventTypes.TranscriptDelta or RealtimeEventTypes.TextDelta when evt.Delta is { } text:
                _assistantText += text;
                Emit(new VoiceEngineEvent.AssistantTranscript(_assistantText, false));
                break;
            case RealtimeEventTypes.TranscriptDone:
                var final = string.IsNullOrWhiteSpace(evt.Transcript) ? _assistantText : evt.Transcript!.Trim();
                if (final.Length > 0) Emit(new VoiceEngineEvent.AssistantTranscript(final, true));
                _assistantText = "";
                break;
            case RealtimeEventTypes.FunctionCall when evt.Name is { } name && evt.CallId is { } callId:
                _ = Task.Run(() => RunToolAsync(callId, name, evt.Arguments));
                break;
            case RealtimeEventTypes.ResponseDone:
                Emit(new VoiceEngineEvent.ResponseDone(_epoch));
                ResetReply();
                break;
            case RealtimeEventTypes.Error when evt.Status == "closed":
                Complete(evt.Message ?? "The realtime session closed.");
                break;
            case RealtimeEventTypes.Error:
                logger.LogWarning("Realtime model error: {Message}", evt.Message);
                Emit(new VoiceEngineEvent.Failed(evt.Message ?? "The realtime model reported an error.", false));
                break;
        }
    }

    private void ResetReply()
    {
        _responding = false;
        _currentItem = null;
        _responseAudioStartedAt = null;
        _assistantText = "";
    }

    private async Task RunToolAsync(string callId, string name, string? arguments)
    {
        string output;
        try
        {
            var result = await tools.InvokeAsync(_context!.OwnerId, _context.ConversationId, name, arguments,
                Lifetime.Token);
            output = JsonSerializer.Serialize(new { result = result.Result, error = result.IsError,
                approvalRequired = result.ApprovalRequired });
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Voice tool {Tool} failed.", name);
            output = JsonSerializer.Serialize(new { result = "That action failed.", error = true });
        }
        try
        {
            await _connection!.SendToolResultAsync(callId, name, output, Lifetime.Token);
            await _connection.CreateResponseAsync(Lifetime.Token);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException) { }
    }

    public override async ValueTask DisposeAsync()
    {
        _microphone.Writer.TryComplete();
        if (_connection is not null) await _connection.DisposeAsync();
        await base.DisposeAsync();
    }
}
