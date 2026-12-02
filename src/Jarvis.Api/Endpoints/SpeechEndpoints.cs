using System.Diagnostics;
using Jarvis.Agents.Speech;
using Jarvis.Application.Conversations;
using Jarvis.Application.Models;
using Jarvis.Application.Speech;
using Jarvis.Application.Usage;
using Jarvis.Api.Errors;

namespace Jarvis.Api.Endpoints;

public sealed record SynthesizeSpeechRequest(string? Text, Guid? MessageId);
public sealed record TranscriptionDto(string Text, string? Language, double? DurationSeconds);

/// <summary>Read-aloud and dictation with the owner's text-to-speech and speech-to-text models.</summary>
internal static class SpeechEndpoints
{
    private const int MaxCharacters = 5_000;
    private const long MaxAudioBytes = 25 * 1024 * 1024;

    private static readonly HashSet<string> AudioTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "audio/wav", "audio/x-wav", "audio/wave", "audio/mpeg", "audio/mp3", "audio/ogg", "audio/opus",
        "audio/webm", "audio/mp4", "audio/m4a", "audio/x-m4a", "audio/aac", "audio/flac"
    };

    public static RouteGroupBuilder MapSpeechEndpoints(this RouteGroupBuilder api, ILogger logger)
    {
        api.MapPost("/speech/synthesize", async (SynthesizeSpeechRequest request, SpeechResolver speech,
            IConversationStore conversations, ICurrentUser currentUser, CancellationToken ct) =>
        {
            var text = request.Text?.Trim();
            if (request.MessageId is { } messageId)
            {
                // Only the owner's own messages can be read aloud.
                var hit = await conversations.FindMessageAsync(currentUser.OwnerId, messageId, ct);
                if (hit is null) return ApiProblemResults.NotFound("That message was not found.");
                text = hit.Message.Content.Trim();
            }
            if (string.IsNullOrEmpty(text)) return EndpointHelpers.Invalid("text", "There is nothing to read aloud.");
            if (text.Length > MaxCharacters) text = text[..MaxCharacters];
            if (await speech.GetSynthesizerAsync(currentUser.OwnerId, ct) is not { } synthesizer)
                return ApiProblemResults.DependencyUnavailable("Choose a text-to-speech model in Settings first.");
            var settings = await speech.GetSettingsAsync(currentUser.OwnerId, ct);
            var started = Stopwatch.GetTimestamp();
            try
            {
                var clip = await synthesizer.SynthesizeAsync(new SpeechSynthesisRequest(text,
                    settings.Assignment(ModelSlots.TextToSpeech)?.Voice, SpeechAudioFormat.Mp3), ct);
                await speech.RecordAsync(currentUser.OwnerId, synthesizer.Provider, synthesizer.Model,
                    UsagePurposes.Speech, text.Length, 0, Stopwatch.GetElapsedTime(started), UsageOutcomes.Completed);
                return Results.File(clip.Audio, clip.Format.MediaType);
            }
            catch (HttpRequestException exception)
            {
                logger.LogWarning(exception, "Read-aloud failed for {Provider} {Model}.", synthesizer.Provider,
                    synthesizer.Model);
                await speech.RecordAsync(currentUser.OwnerId, synthesizer.Provider, synthesizer.Model,
                    UsagePurposes.Speech, 0, 0, Stopwatch.GetElapsedTime(started), UsageOutcomes.Failed);
                return ApiProblemResults.BadGateway("The text-to-speech model is temporarily unavailable.");
            }
            finally
            {
                if (synthesizer is IAsyncDisposable disposable) await disposable.DisposeAsync();
            }
        }).WithName("SynthesizeSpeech");

        api.MapPost("/speech/transcribe", async (IFormFile? file, string? language, SpeechResolver speech,
            ICurrentUser currentUser, CancellationToken ct) =>
        {
            if (file is null || file.Length == 0) return EndpointHelpers.Invalid("file", "Attach the recorded audio.");
            if (file.Length > MaxAudioBytes) return EndpointHelpers.Invalid("file", "Keep recordings under 25 MB.");
            var mediaType = (file.ContentType ?? "").Split(';')[0].Trim();
            if (!AudioTypes.Contains(mediaType))
                return EndpointHelpers.Invalid("file", "Send WAV, MP3, OGG, WebM, M4A or FLAC audio.");
            if (language is { Length: > 16 }) return EndpointHelpers.Invalid("language", "Use a language code such as en.");
            if (await speech.GetTranscriberAsync(currentUser.OwnerId, ct) is not { } transcriber)
                return ApiProblemResults.DependencyUnavailable("Choose a speech-to-text model in Settings first.");
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, ct);
            var started = Stopwatch.GetTimestamp();
            try
            {
                var transcript = await transcriber.TranscribeAsync(buffer.ToArray(), mediaType, language, ct);
                await speech.RecordAsync(currentUser.OwnerId, transcriber.Provider, transcriber.Model,
                    UsagePurposes.Transcription, 0, transcript.DurationSeconds ?? 0, Stopwatch.GetElapsedTime(started),
                    UsageOutcomes.Completed);
                return Results.Ok(new TranscriptionDto(transcript.Text, transcript.Language,
                    transcript.DurationSeconds));
            }
            catch (HttpRequestException exception)
            {
                logger.LogWarning(exception, "Dictation failed for {Provider} {Model}.", transcriber.Provider,
                    transcriber.Model);
                return ApiProblemResults.BadGateway("The speech-to-text model is temporarily unavailable.");
            }
        }).WithName("TranscribeSpeech").DisableAntiforgery();

        return api;
    }
}
