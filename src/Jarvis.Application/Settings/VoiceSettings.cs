namespace Jarvis.Application.Settings;

/// <param name="Voice">The Codex realtime voice. Other engines use the voice on their model slot.</param>
/// <param name="Engine">Which <see cref="VoiceEngines"/> value runs voice mode.</param>
/// <param name="Backchannels">Short spoken acknowledgments during long user turns (cascade engine).</param>
/// <param name="Speculation">Start answering before the user has finished speaking (cascade engine).</param>
public sealed record VoiceSettings(bool HandsFree = true, bool Captions = true, string? Voice = null,
    string? Engine = null, bool Backchannels = true, bool Speculation = true)
{
    public static VoiceSettings Default { get; } = new();

    /// <summary>The engine to run; stored documents from before engine selection run Codex realtime.</summary>
    public string EffectiveEngine => VoiceEngines.Normalize(Engine) ?? VoiceEngines.CodexRealtime;
}

/// <summary>Interchangeable voice-mode engines.</summary>
public static class VoiceEngines
{
    /// <summary>Codex CLI realtime speech-to-speech on the host's ChatGPT account.</summary>
    public const string CodexRealtime = "codex-realtime";

    /// <summary>A native speech-to-speech model from the realtime slot (for example through Vercel AI Gateway).</summary>
    public const string NativeRealtime = "native-realtime";

    /// <summary>Streaming speech-to-text, the voice language model and streaming text-to-speech.</summary>
    public const string Cascade = "cascade";

    public static IReadOnlyList<string> All { get; } = [CodexRealtime, NativeRealtime, Cascade];

    public static string? Normalize(string? engine)
    {
        var value = engine?.Trim().ToLowerInvariant();
        return value is not null && All.Contains(value) ? value : null;
    }
}

/// <summary>
/// Picks a voice the installed Codex CLI reported. An empty catalog leaves the choice to that CLI.
/// </summary>
public static class VoiceSelection
{
    public static string? Resolve(string? selected, IEnumerable<string> supported, string? cliDefault)
    {
        var voices = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var voice in supported)
        {
            var id = voice.Trim().ToLowerInvariant();
            if (id.Length == 0 || !seen.Add(id)) continue;
            voices.Add(id);
        }
        var chosen = Token(selected);
        if (voices.Count == 0) return chosen;
        if (chosen is not null && seen.Contains(chosen)) return chosen;
        var fallback = Token(cliDefault);
        if (fallback is not null && seen.Contains(fallback)) return fallback;
        return voices[0];
    }

    private static string? Token(string? value)
    {
        var voice = value?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(voice) ? null : voice;
    }
}
