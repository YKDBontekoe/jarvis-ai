using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Jarvis.Agents.ModelProviders;
using Jarvis.Application.Models;
using Jarvis.Application.Speech;

namespace Jarvis.Agents.Speech;

/// <summary>PCM and container helpers shared by every speech provider.</summary>
public static class SpeechAudio
{
    public static string Extension(string mediaType) => mediaType switch
    {
        "audio/wav" or "audio/x-wav" or "audio/wave" => ".wav",
        "audio/mpeg" or "audio/mp3" => ".mp3",
        "audio/ogg" or "audio/opus" => ".ogg",
        "audio/webm" => ".webm",
        "audio/mp4" or "audio/m4a" or "audio/aac" or "audio/x-m4a" => ".m4a",
        "audio/flac" => ".flac",
        _ => ".bin"
    };

    /// <summary>Wraps 16-bit mono PCM in a WAV header.</summary>
    public static byte[] ToWav(ReadOnlySpan<byte> pcm, int sampleRate)
    {
        var wav = new byte[44 + pcm.Length];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), 36 + pcm.Length);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(wav, 8);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), pcm.Length);
        pcm.CopyTo(wav.AsSpan(44));
        return wav;
    }

    /// <summary>Returns the PCM payload and sample rate of a 16-bit mono WAV, or null for anything else.</summary>
    public static (byte[] Pcm, int SampleRate)? FromWav(ReadOnlySpan<byte> wav)
    {
        if (wav.Length < 44 || !wav[..4].SequenceEqual("RIFF"u8) || !wav.Slice(8, 4).SequenceEqual("WAVE"u8))
            return null;
        var offset = 12;
        int? rate = null;
        short channels = 1, bits = 16;
        while (offset + 8 <= wav.Length)
        {
            var id = wav.Slice(offset, 4);
            var size = BinaryPrimitives.ReadInt32LittleEndian(wav.Slice(offset + 4, 4));
            var body = offset + 8;
            if (id.SequenceEqual("fmt "u8) && body + 16 <= wav.Length)
            {
                channels = BinaryPrimitives.ReadInt16LittleEndian(wav.Slice(body + 2, 2));
                rate = BinaryPrimitives.ReadInt32LittleEndian(wav.Slice(body + 4, 4));
                bits = BinaryPrimitives.ReadInt16LittleEndian(wav.Slice(body + 14, 2));
            }
            else if (id.SequenceEqual("data"u8) && rate is { } sampleRate && channels == 1 && bits == 16)
                return (wav.Slice(body, Math.Min(size < 0 ? int.MaxValue : size, wav.Length - body)).ToArray(),
                    sampleRate);
            offset = body + Math.Max(0, size) + (size & 1);
        }
        return null;
    }

    /// <summary>Linear-interpolation resampler for 16-bit mono PCM; good enough for speech.</summary>
    public static short[] Resample(ReadOnlySpan<short> input, int fromRate, int toRate)
    {
        if (fromRate == toRate || input.Length == 0) return input.ToArray();
        var length = (int)((long)input.Length * toRate / fromRate);
        var output = new short[length];
        var step = (double)fromRate / toRate;
        for (var i = 0; i < length; i++)
        {
            var position = i * step;
            var index = (int)position;
            var fraction = position - index;
            var a = input[Math.Min(index, input.Length - 1)];
            var b = input[Math.Min(index + 1, input.Length - 1)];
            output[i] = (short)Math.Round(a + (b - a) * fraction);
        }
        return output;
    }

    public static short[] ToSamples(ReadOnlySpan<byte> bytes)
    {
        var samples = new short[bytes.Length / 2];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(i * 2, 2));
        return samples;
    }

    public static byte[] ToBytes(ReadOnlySpan<short> samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), samples[i]);
        return bytes;
    }
}

/// <summary>
/// OpenRouter's OpenAI-compatible audio routes: <c>POST /audio/speech</c> returns the audio bytes and
/// <c>POST /audio/transcriptions</c> takes a multipart file. Neither streams, so the voice pipeline wraps them in
/// <see cref="SentenceSynthesisStream"/> and <see cref="BufferedTranscriptionStream"/>.
/// </summary>
public sealed class OpenRouterSpeech(HttpClient http, ModelProviderEndpoints endpoints, string apiKey, string model,
    string? defaultVoice) : ISpeechSynthesizer, ISpeechTranscriber
{
    public string Provider => ModelProviderIds.OpenRouter;
    public string Model => model;
    public bool SupportsStreaming => false;

    public async Task<SynthesizedSpeech> SynthesizeAsync(SpeechSynthesisRequest request,
        CancellationToken cancellationToken)
    {
        var format = request.Format.IsPcm ? "pcm" : request.Format.MediaType == "audio/wav" ? "wav" : "mp3";
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoints.OpenRouter, "audio/speech"))
        {
            Content = System.Net.Http.Json.JsonContent.Create(new
            {
                model, input = request.Text, voice = request.Voice ?? defaultVoice ?? "alloy",
                response_format = format, speed = request.Speed
            }, options: SpeechJson.Options)
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await http.SendAsync(message, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"OpenRouter speech failed ({(int)response.StatusCode}).", null,
                response.StatusCode);
        return new SynthesizedSpeech(await response.Content.ReadAsByteArrayAsync(cancellationToken),
            request.Format.IsPcm ? SpeechAudioFormat.Pcm(request.Format.SampleRate ?? 24000) : request.Format);
    }

    public Task<IStreamingSynthesis> OpenStreamAsync(string? voice, int sampleRate,
        CancellationToken cancellationToken) =>
        Task.FromResult<IStreamingSynthesis>(new SentenceSynthesisStream(this, voice ?? defaultVoice, sampleRate));

    public async Task<SpeechTranscript> TranscribeAsync(byte[] audio, string mediaType, string? language,
        CancellationToken cancellationToken)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(model), "model");
        if (language is not null) form.Add(new StringContent(language), "language");
        var file = new ByteArrayContent(audio);
        file.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        form.Add(file, "file", "audio" + SpeechAudio.Extension(mediaType));
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoints.OpenRouter, "audio/transcriptions"))
        {
            Content = form
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await http.SendAsync(message, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"OpenRouter transcription failed ({(int)response.StatusCode}).", null,
                response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var root = document.RootElement;
        return new SpeechTranscript(root.TryGetProperty("text", out var text) ? text.GetString() ?? "" : "",
            root.TryGetProperty("language", out var lang) && lang.ValueKind == JsonValueKind.String ? lang.GetString() : null,
            root.TryGetProperty("duration", out var duration) && duration.TryGetDouble(out var seconds) ? seconds : null);
    }

    public Task<IStreamingTranscription> OpenStreamAsync(int sampleRate, string? language,
        CancellationToken cancellationToken) =>
        Task.FromResult<IStreamingTranscription>(new BufferedTranscriptionStream(this, sampleRate, language));
}

/// <summary>
/// Incremental synthesis on top of a whole-clip model: text is split at sentence ends and each sentence is
/// synthesized as soon as it is complete, so the first sentence plays while the rest is still being written.
/// </summary>
public sealed class SentenceSynthesisStream(ISpeechSynthesizer synthesizer, string? voice, int sampleRate)
    : IStreamingSynthesis
{
    private readonly StringBuilder _pending = new();
    private readonly Channel<string> _sentences = Channel.CreateUnbounded<string>();
    private readonly CancellationTokenSource _abort = new();

    public ValueTask SendTextAsync(string delta, CancellationToken cancellationToken)
    {
        _pending.Append(delta);
        foreach (var sentence in TextChunker.TakeSentences(_pending)) _sentences.Writer.TryWrite(sentence);
        return ValueTask.CompletedTask;
    }

    public ValueTask CompleteAsync(CancellationToken cancellationToken)
    {
        var rest = _pending.ToString().Trim();
        _pending.Clear();
        if (rest.Length > 0) _sentences.Writer.TryWrite(rest);
        _sentences.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }

    public ValueTask AbortAsync()
    {
        _sentences.Writer.TryComplete();
        _abort.Cancel();
        return ValueTask.CompletedTask;
    }

    public async IAsyncEnumerable<SpeechAudioChunk> ReadAudioAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _abort.Token);
        await foreach (var sentence in _sentences.Reader.ReadAllAsync(linked.Token))
        {
            var clip = await synthesizer.SynthesizeAsync(
                new SpeechSynthesisRequest(sentence, voice, SpeechAudioFormat.Wav), linked.Token);
            if (SpeechAudio.FromWav(clip.Audio) is { } pcm)
            {
                var samples = SpeechAudio.Resample(SpeechAudio.ToSamples(pcm.Pcm), pcm.SampleRate, sampleRate);
                yield return new SpeechAudioChunk(SpeechAudio.ToBytes(samples), sampleRate);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _abort.Cancel();
        _abort.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Live transcription on top of a recorded-audio model: audio is buffered and the utterance is transcribed when
/// the voice pipeline commits the turn.
/// </summary>
public sealed class BufferedTranscriptionStream(ISpeechTranscriber transcriber, int sampleRate, string? language)
    : IStreamingTranscription
{
    private readonly MemoryStream _audio = new();
    private readonly Channel<TranscriptionEvent> _events = Channel.CreateUnbounded<TranscriptionEvent>();
    private readonly object _gate = new();

    public ValueTask SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            // Keep at most two minutes of speech per utterance.
            if (_audio.Length < sampleRate * 2 * 120) _audio.Write(pcm.Span);
        }
        return ValueTask.CompletedTask;
    }

    public async ValueTask CommitAsync(CancellationToken cancellationToken)
    {
        byte[] pcm;
        lock (_gate)
        {
            pcm = _audio.ToArray();
            _audio.SetLength(0);
        }
        if (pcm.Length < sampleRate / 5) return; // under 100 ms: nothing was said
        try
        {
            var transcript = await transcriber.TranscribeAsync(SpeechAudio.ToWav(pcm, sampleRate), "audio/wav", language,
                cancellationToken);
            _events.Writer.TryWrite(new TranscriptionEvent.Final(transcript.Text));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _events.Writer.TryWrite(new TranscriptionEvent.Failed(exception.Message));
        }
    }

    public IAsyncEnumerable<TranscriptionEvent> ReadEventsAsync(CancellationToken cancellationToken) =>
        _events.Reader.ReadAllAsync(cancellationToken);

    public ValueTask DisposeAsync()
    {
        _events.Writer.TryComplete();
        _audio.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Splits streamed model text into speakable pieces.</summary>
public static class TextChunker
{
    private static readonly char[] SentenceEnds = ['.', '!', '?', '…', '\n'];
    private static readonly char[] ClauseEnds = [',', ';', ':', '—'];

    /// <summary>Removes and returns every complete sentence at the front of <paramref name="buffer"/>.</summary>
    public static IEnumerable<string> TakeSentences(StringBuilder buffer)
    {
        var results = new List<string>();
        while (true)
        {
            var text = buffer.ToString();
            var end = FindBoundary(text, SentenceEnds, 2);
            if (end < 0) break;
            var sentence = text[..(end + 1)].Trim();
            buffer.Remove(0, end + 1);
            if (sentence.Length > 0) results.Add(sentence);
        }
        return results;
    }

    /// <summary>
    /// Returns the next chunk to send to a streaming synthesizer, or null to keep waiting. The first chunk of a
    /// reply flushes early, at a clause boundary after a few words, so audio starts as soon as possible; later
    /// chunks wait for sentence ends so prosody stays natural.
    /// </summary>
    public static string? TakeChunk(StringBuilder buffer, bool first, int firstWords = 6)
    {
        var text = buffer.ToString();
        var end = FindBoundary(text, SentenceEnds, 1);
        if (end < 0 && first && WordCount(text) >= firstWords) end = FindBoundary(text, ClauseEnds, 1);
        if (end < 0 && WordCount(text) >= (first ? 14 : 40))
            end = text.LastIndexOf(' ') is var space and > 0 ? space : -1;
        if (end < 0) return null;
        var chunk = text[..(end + 1)];
        buffer.Remove(0, end + 1);
        return chunk;
    }

    private static int FindBoundary(string text, char[] ends, int minimumLength)
    {
        for (var i = minimumLength - 1; i < text.Length; i++)
        {
            if (Array.IndexOf(ends, text[i]) < 0) continue;
            // A boundary needs whitespace after it, so "3.5" and "e.g." mid-word do not split.
            if (text[i] != '\n' && (i + 1 >= text.Length || !char.IsWhiteSpace(text[i + 1]))) continue;
            if (text[i] == '.' && i > 0 && char.IsDigit(text[i - 1]) && i + 1 < text.Length &&
                char.IsDigit(text[i + 1])) continue;
            return i;
        }
        return -1;
    }

    private static int WordCount(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
}
