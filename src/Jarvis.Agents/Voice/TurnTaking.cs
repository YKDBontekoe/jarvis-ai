using System.Text.RegularExpressions;

namespace Jarvis.Agents.Voice;

/// <summary>
/// Energy voice activity detection on 16-bit PCM frames (20 ms each), with an adaptive noise floor so a fan or a
/// car does not count as speech. Speech starts after <see cref="StartFrames"/> loud frames in a row and ends after
/// the signal stays near the floor; <see cref="SilenceMs"/> then grows until the next speech.
/// </summary>
public sealed class VoiceActivityDetector
{
    public const int StartFrames = 3;
    private const double MinimumFloorDb = -62;
    private const double SpeechMarginDb = 11;
    private const double ReleaseMarginDb = 6;

    private double _floorDb = -55;
    private int _loudFrames;
    private int _quietFrames;

    public bool IsSpeaking { get; private set; }

    /// <summary>Continuous speech so far in the current speech burst.</summary>
    public double SpeechMs { get; private set; }

    /// <summary>Silence since the last speech ended (0 while speaking).</summary>
    public double SilenceMs { get; private set; }

    public double LastLevelDb { get; private set; } = MinimumFloorDb;

    /// <summary>Feeds one frame; returns Started or Ended on a transition, otherwise None.</summary>
    public VadTransition Process(ReadOnlySpan<short> frame, int sampleRate)
    {
        if (frame.Length == 0) return VadTransition.None;
        var frameMs = frame.Length * 1000.0 / sampleRate;
        var level = LevelDb(frame);
        LastLevelDb = level;
        var loud = level > _floorDb + SpeechMarginDb;
        var quiet = level < _floorDb + ReleaseMarginDb;

        // The floor follows quiet frames quickly and loud ones very slowly, so it tracks background noise only.
        if (!IsSpeaking && !loud)
            _floorDb = Math.Max(MinimumFloorDb, _floorDb + (level - _floorDb) * (level < _floorDb ? 0.2 : 0.05));

        if (!IsSpeaking)
        {
            SilenceMs += frameMs;
            _loudFrames = loud ? _loudFrames + 1 : 0;
            if (_loudFrames < StartFrames) return VadTransition.None;
            IsSpeaking = true;
            SpeechMs = _loudFrames * frameMs;
            SilenceMs = 0;
            _quietFrames = 0;
            return VadTransition.Started;
        }

        SpeechMs += frameMs;
        _quietFrames = quiet ? _quietFrames + 1 : 0;
        // Short dips inside words (plosives, stops) are not the end of speech.
        if (_quietFrames * frameMs < 80) return VadTransition.None;
        IsSpeaking = false;
        _loudFrames = 0;
        SilenceMs = _quietFrames * frameMs;
        SpeechMs = 0;
        return VadTransition.Ended;
    }

    public static double LevelDb(ReadOnlySpan<short> frame)
    {
        double sum = 0;
        foreach (var sample in frame) sum += (double)sample * sample;
        var rms = Math.Sqrt(sum / frame.Length) / short.MaxValue;
        return rms <= 0 ? -96 : Math.Max(-96, 20 * Math.Log10(rms));
    }
}

public enum VadTransition
{
    None,
    Started,
    Ended
}

public enum Completeness
{
    Incomplete,
    Unknown,
    Complete
}

/// <summary>
/// Decides when the user has finished their turn by combining silence length with what was said: a finished
/// sentence ends the turn after a short pause, a trailing "and…" or "um" waits much longer. The pause it accepts
/// adapts to how long this speaker pauses mid-sentence.
/// </summary>
public sealed partial class TurnDetector
{
    public const double MinimumCompleteMs = 220;
    public const double UnknownMs = 600;
    public const double IncompleteMs = 1_100;

    /// <summary>Silence after which a speculative answer may start (well before the turn is committed).</summary>
    public const double SpeculateAfterMs = 140;

    /// <summary>A transcript that already ends a sentence may be speculated on as soon as the voice stops.</summary>
    public const double SpeculateCompleteAfterMs = 60;

    private readonly List<double> _midTurnPauses = [];

    private static readonly HashSet<string> TrailingWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "and", "but", "or", "so", "because", "then", "um", "uh", "erm", "hmm", "like", "the", "a", "an", "to", "of",
        "with", "for", "in", "on", "at", "from", "my", "your", "our", "their", "is", "are", "was", "if", "when",
        "that", "which", "who", "about", "maybe", "also", "plus", "i", "we", "you", "it's", "i'm", "let's", "can",
        "could", "would", "should", "will", "just", "en", "maar", "of", "dus", "omdat", "de", "het", "een"
    };

    public static Completeness Assess(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return Completeness.Incomplete;
        var last = trimmed[^1];
        if (last is ',' or '-' or '—' or ':' or ';') return Completeness.Incomplete;
        var words = WordPattern().Matches(trimmed).Select(match => match.Value).ToArray();
        if (words.Length == 0) return Completeness.Unknown;
        if (TrailingWords.Contains(words[^1])) return Completeness.Incomplete;
        if (last is '.' or '?' or '!' or '…') return trimmed.EndsWith("...", StringComparison.Ordinal)
            ? Completeness.Incomplete
            : Completeness.Complete;
        return words.Length >= 3 ? Completeness.Unknown : Completeness.Incomplete;
    }

    /// <summary>How long the silence must last before this text counts as a finished turn.</summary>
    public double RequiredSilenceMs(string text) => Assess(text) switch
    {
        Completeness.Complete => CompleteMs,
        Completeness.Unknown => Math.Max(UnknownMs, CompleteMs + 250),
        _ => IncompleteMs
    };

    /// <summary>The short pause that ends a clearly finished sentence, adapted to this speaker.</summary>
    public double CompleteMs
    {
        get
        {
            if (_midTurnPauses.Count < 3) return 300;
            var sorted = _midTurnPauses.Order().ToArray();
            var p75 = sorted[(int)Math.Floor(0.75 * (sorted.Length - 1))];
            return Math.Clamp(p75 + 80, MinimumCompleteMs, 520);
        }
    }

    public bool IsTurnOver(string text, double silenceMs) =>
        text.Trim().Length > 0 && silenceMs >= RequiredSilenceMs(text);

    /// <summary>Speculation needs a short pause and a transcript that already reads as a request.</summary>
    public static bool MaySpeculate(string text, double silenceMs)
    {
        if (WordPattern().Matches(text).Count < 2) return false;
        return Assess(text) switch
        {
            Completeness.Complete => silenceMs >= SpeculateCompleteAfterMs,
            Completeness.Unknown => silenceMs >= SpeculateAfterMs,
            _ => false
        };
    }

    /// <summary>A pause the speaker resumed after: learn from it so their natural rhythm is not cut off.</summary>
    public void RecordMidTurnPause(double pauseMs)
    {
        if (pauseMs is < 80 or > 2_000) return;
        _midTurnPauses.Add(pauseMs);
        if (_midTurnPauses.Count > 40) _midTurnPauses.RemoveAt(0);
    }

    /// <summary>True when the speculative input and the final transcript ask the same thing.</summary>
    public static bool SameIntent(string speculated, string final)
    {
        var a = Normalize(speculated);
        var b = Normalize(final);
        if (a == b) return true;
        if (a.Length == 0 || b.Length == 0) return false;
        var left = a.Split(' ');
        var right = b.Split(' ');
        // Long requests may differ by a recognizer revision; short ones must match word for word, because one word
        // ("call mum" / "call dad") can be the whole request.
        if (right.Length > left.Length + 1) return false;
        return WordDistance(left, right) <= right.Length / 8;
    }

    private static readonly Dictionary<string, string> Contractions = new(StringComparer.Ordinal)
    {
        ["what's"] = "what is", ["it's"] = "it is", ["that's"] = "that is", ["there's"] = "there is",
        ["i'm"] = "i am", ["you're"] = "you are", ["we're"] = "we are", ["they're"] = "they are",
        ["don't"] = "do not", ["doesn't"] = "does not", ["can't"] = "can not", ["won't"] = "will not",
        ["isn't"] = "is not", ["i'll"] = "i will", ["let's"] = "let us", ["i've"] = "i have", ["what're"] = "what are"
    };

    private static readonly HashSet<string> Fillers = new(StringComparer.Ordinal) { "um", "uh", "erm", "hmm", "uhm" };

    private static string Normalize(string text) =>
        string.Join(' ', WordPattern().Matches(text.ToLowerInvariant().Replace('’', '\''))
            .Select(match => Contractions.GetValueOrDefault(match.Value, match.Value))
            .Where(word => !Fillers.Contains(word)));

    private static int WordDistance(string[] a, string[] b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }

    [GeneratedRegex(@"[\p{L}\p{N}']+")]
    private static partial Regex WordPattern();
}

/// <summary>
/// When a short spoken acknowledgment ("mm-hm") helps during a long user turn: a mid-sentence pause in a turn that
/// has gone on for a while, never while Jarvis speaks, and rarely.
/// </summary>
public sealed class BackchannelPolicy(double minimumTurnMs = 4_000, double minimumGapMs = 9_000)
{
    private double? _lastAt;
    private bool _usedThisTurn;

    public void NewTurn() => _usedThisTurn = false;

    public bool ShouldAcknowledge(double now, double userTurnMs, double silenceMs, string partial,
        bool assistantSpeaking)
    {
        if (assistantSpeaking || _usedThisTurn || userTurnMs < minimumTurnMs) return false;
        if (silenceMs is < 350 or > 900) return false;
        if (TurnDetector.Assess(partial) == Completeness.Complete) return false;
        if (_lastAt is { } last && (now - last) * 1000 < minimumGapMs) return false;
        _lastAt = now;
        _usedThisTurn = true;
        return true;
    }
}

/// <summary>Timestamps of one voice turn (seconds on the monotonic clock) and the latencies derived from them.</summary>
public sealed class VoiceTurnTimeline(string engine, int epoch)
{
    public string Engine { get; } = engine;
    public int Epoch { get; } = epoch;
    public bool Speculative { get; set; }
    public bool SpeculationDiscarded { get; set; }
    public double? SpeechEndAt { get; set; }
    public double? CommittedAt { get; set; }
    public double? SttFinalAt { get; set; }
    public double? LlmStartedAt { get; set; }
    public double? LlmFirstTokenAt { get; set; }
    public double? TtsFirstAudioAt { get; set; }
    public double? FirstFeedbackAt { get; set; }
    public double? FirstAudioPublishedAt { get; set; }

    public VoiceTurnMetrics ToMetrics() => new(Engine, Speculative,
        Ms(SpeechEndAt, FirstFeedbackAt), Ms(SpeechEndAt, FirstAudioPublishedAt), Ms(SpeechEndAt, CommittedAt),
        Ms(SpeechEndAt, SttFinalAt), Ms(LlmStartedAt, LlmFirstTokenAt), Ms(LlmFirstTokenAt, TtsFirstAudioAt), null);

    private static double? Ms(double? from, double? to) =>
        from is { } a && to is { } b && b >= a ? Math.Round((b - a) * 1000, 1) : null;
}

/// <summary>Latencies of one turn in milliseconds; null where a stage did not happen.</summary>
/// <param name="PerceivedMs">End of the user's speech until the first audible or visible response.</param>
/// <param name="ResponseMs">End of the user's speech until Jarvis' first reply audio was published.</param>
/// <param name="InterruptionMs">User speech detected until Jarvis' audio stopped.</param>
public sealed record VoiceTurnMetrics(string Engine, bool Speculative, double? PerceivedMs, double? ResponseMs,
    double? TurnDetectionMs, double? TranscriptionMs, double? LlmFirstTokenMs, double? TtsFirstAudioMs,
    double? InterruptionMs);
