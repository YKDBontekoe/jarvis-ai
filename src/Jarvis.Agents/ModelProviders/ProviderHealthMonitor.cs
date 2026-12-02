using System.Collections.Concurrent;
using Jarvis.Application.Models;

namespace Jarvis.Agents.ModelProviders;

/// <summary>
/// Tracks recent successes, failures and latency per provider (all owners share one view of a provider's health)
/// and opens a short circuit after repeated failures so fallbacks are tried first instead of waiting on timeouts.
/// </summary>
public sealed class ProviderHealthMonitor(TimeProvider? clock = null)
{
    public const int FailuresToOpen = 3;
    public static readonly TimeSpan OpenFor = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, State> _states = new(StringComparer.Ordinal);

    private sealed class State
    {
        public int ConsecutiveFailures;
        public int RecentFailures;
        public double? LatencyMs;
        public DateTimeOffset? CheckedAt;
        public string? LastError;
        public DateTimeOffset? OpenUntil;
    }

    public void RecordSuccess(string provider, double latencyMs)
    {
        var state = _states.GetOrAdd(provider, _ => new State());
        lock (state)
        {
            state.ConsecutiveFailures = 0;
            state.RecentFailures = Math.Max(0, state.RecentFailures - 1);
            // Exponential moving average keeps one slow call from dominating.
            state.LatencyMs = state.LatencyMs is { } previous ? previous * 0.7 + latencyMs * 0.3 : latencyMs;
            state.CheckedAt = _clock.GetUtcNow();
            state.OpenUntil = null;
        }
    }

    public void RecordFailure(string provider, string error)
    {
        var state = _states.GetOrAdd(provider, _ => new State());
        lock (state)
        {
            state.ConsecutiveFailures++;
            state.RecentFailures = Math.Min(state.RecentFailures + 1, 20);
            state.CheckedAt = _clock.GetUtcNow();
            state.LastError = error.Length > 300 ? error[..300] : error;
            if (state.ConsecutiveFailures >= FailuresToOpen) state.OpenUntil = _clock.GetUtcNow() + OpenFor;
        }
    }

    /// <summary>True while the provider recently failed repeatedly; callers should prefer a fallback.</summary>
    public bool IsOpen(string provider) =>
        _states.TryGetValue(provider, out var state) && state.OpenUntil is { } until && until > _clock.GetUtcNow();

    public ProviderHealth Get(string provider)
    {
        if (!_states.TryGetValue(provider, out var state))
            return new ProviderHealth(provider, ProviderHealthStatus.Unknown, null, null, 0, null);
        lock (state)
        {
            var status = IsOpen(provider) ? ProviderHealthStatus.Down
                : state.ConsecutiveFailures > 0 || state.RecentFailures > 2 ? ProviderHealthStatus.Degraded
                : ProviderHealthStatus.Healthy;
            return new ProviderHealth(provider, status, state.CheckedAt,
                state.LatencyMs is { } latency ? Math.Round(latency, 1) : null, state.RecentFailures,
                state.LastError, state.OpenUntil);
        }
    }
}
