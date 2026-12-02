using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Jarvis.Agents.Voice;
using Jarvis.Api.Telemetry;

namespace Jarvis.Api.Realtime.Engines;

/// <summary>The latency goals voice mode is measured against. Engineering targets, not provider guarantees.</summary>
public sealed record VoiceLatencyTargets(double PerceivedMs = 150, double SpeculativeMs = 300, double ResponseMs = 800,
    double InterruptionMs = 80)
{
    public static VoiceLatencyTargets From(IConfiguration configuration) => new(
        configuration.GetValue("Voice:Targets:PerceivedMs", 150.0),
        configuration.GetValue("Voice:Targets:SpeculativeMs", 300.0),
        configuration.GetValue("Voice:Targets:ResponseMs", 800.0),
        configuration.GetValue("Voice:Targets:InterruptionMs", 80.0));
}

public sealed record VoiceMetricSummary(string Metric, int Count, double? P50, double? P95, double? Target,
    bool MeetsTarget);

public sealed record VoiceMetricsDto(int Turns, IReadOnlyList<VoiceMetricSummary> Metrics,
    IReadOnlyList<VoiceTurnMetricsRow> Recent, VoiceLatencyTargets Targets);

public sealed record VoiceTurnMetricsRow(DateTimeOffset At, VoiceTurnMetrics Metrics);

/// <summary>
/// Measured end-to-end voice latency: every turn's timeline goes to OpenTelemetry histograms and to a small
/// per-owner window that Settings shows as p50/p95 against the targets.
/// </summary>
public sealed class VoiceMetricsStore(VoiceLatencyTargets targets, ILogger<VoiceMetricsStore> logger)
{
    private const int Window = 100;
    private static readonly Histogram<double> Perceived = JarvisDiagnostics.Meter.CreateHistogram<double>(
        "jarvis.voice.perceived_latency", "ms", "End of user speech until the first audible or visible response.");
    private static readonly Histogram<double> Response = JarvisDiagnostics.Meter.CreateHistogram<double>(
        "jarvis.voice.response_latency", "ms", "End of user speech until the first reply audio was published.");
    private static readonly Histogram<double> Interruption = JarvisDiagnostics.Meter.CreateHistogram<double>(
        "jarvis.voice.interruption_latency", "ms", "User speech over a reply until the reply audio stopped.");
    private static readonly Histogram<double> Stage = JarvisDiagnostics.Meter.CreateHistogram<double>(
        "jarvis.voice.stage_latency", "ms", "Latency of one voice pipeline stage.");

    private readonly ConcurrentDictionary<Guid, ConcurrentQueue<VoiceTurnMetricsRow>> _owners = new();

    public VoiceLatencyTargets Targets => targets;

    public void Record(Guid ownerId, VoiceTurnMetrics metrics)
    {
        var tags = new TagList { { "engine", metrics.Engine }, { "speculative", metrics.Speculative } };
        if (metrics.PerceivedMs is { } perceived) Perceived.Record(perceived, tags);
        if (metrics.ResponseMs is { } response) Response.Record(response, tags);
        if (metrics.InterruptionMs is { } interruption) Interruption.Record(interruption, tags);
        RecordStage("turn_detection", metrics.TurnDetectionMs, tags);
        RecordStage("transcription", metrics.TranscriptionMs, tags);
        RecordStage("llm_first_token", metrics.LlmFirstTokenMs, tags);
        RecordStage("tts_first_audio", metrics.TtsFirstAudioMs, tags);

        var queue = _owners.GetOrAdd(ownerId, _ => new ConcurrentQueue<VoiceTurnMetricsRow>());
        queue.Enqueue(new VoiceTurnMetricsRow(DateTimeOffset.UtcNow, metrics));
        while (queue.Count > Window) queue.TryDequeue(out _);

        var limit = metrics.Speculative ? targets.SpeculativeMs : targets.ResponseMs;
        if (metrics.ResponseMs > limit)
            logger.LogInformation(
                "Voice reply took {Response} ms ({Engine}, speculative {Speculative}); the target is {Target} ms.",
                metrics.ResponseMs, metrics.Engine, metrics.Speculative, limit);
    }

    private static void RecordStage(string stage, double? value, TagList tags)
    {
        if (value is not { } ms) return;
        var stageTags = tags;
        stageTags.Add("stage", stage);
        Stage.Record(ms, stageTags);
    }

    public VoiceMetricsDto Summary(Guid ownerId)
    {
        var rows = _owners.TryGetValue(ownerId, out var queue) ? queue.ToArray() : [];
        var metrics = rows.Select(row => row.Metrics).ToArray();
        return new VoiceMetricsDto(rows.Length,
        [
            Summarize("perceived", metrics.Select(m => m.PerceivedMs), targets.PerceivedMs),
            Summarize("speculative_response", metrics.Where(m => m.Speculative).Select(m => m.ResponseMs),
                targets.SpeculativeMs),
            Summarize("response", metrics.Where(m => !m.Speculative).Select(m => m.ResponseMs), targets.ResponseMs),
            Summarize("interruption", metrics.Select(m => m.InterruptionMs), targets.InterruptionMs),
            Summarize("transcription", metrics.Select(m => m.TranscriptionMs), null),
            Summarize("llm_first_token", metrics.Select(m => m.LlmFirstTokenMs), null),
            Summarize("tts_first_audio", metrics.Select(m => m.TtsFirstAudioMs), null)
        ], rows.TakeLast(20).Reverse().ToArray(), targets);
    }

    public static VoiceMetricSummary Summarize(string name, IEnumerable<double?> values, double? target)
    {
        var sorted = values.Where(value => value is not null).Select(value => value!.Value).Order().ToArray();
        double? p50 = sorted.Length == 0 ? null : Percentile(sorted, 0.5);
        double? p95 = sorted.Length == 0 ? null : Percentile(sorted, 0.95);
        return new VoiceMetricSummary(name, sorted.Length, p50, p95, target,
            target is { } goal && p50 is { } median && median <= goal);
    }

    private static double Percentile(double[] sorted, double percentile)
    {
        var rank = percentile * (sorted.Length - 1);
        var low = (int)Math.Floor(rank);
        var high = (int)Math.Ceiling(rank);
        return Math.Round(sorted[low] + (sorted[high] - sorted[low]) * (rank - low), 1);
    }
}
