using System;
using System.Collections.Generic;

namespace PCMonitorLite.Hardware;

/// <summary>
/// Applies bounded exponential backoff to hardware update failures.
/// Keys are compared by reference because LibreHardwareMonitor hardware objects
/// represent live device instances.
/// </summary>
public sealed class HardwareUpdateRetryPolicy<TKey> where TKey : class
{
    private static readonly TimeSpan MaximumDelay = TimeSpan.FromSeconds(30);
    private readonly object _sync = new();
    private readonly Dictionary<TKey, RetryState> _states = new(ReferenceEqualityComparer.Instance);

    public bool ShouldAttempt(TKey hardware, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        lock (_sync)
            return !_states.TryGetValue(hardware, out var state) || nowUtc >= state.NextAttemptUtc;
    }

    public TimeSpan RecordFailure(TKey hardware, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        lock (_sync)
        {
            int failures = _states.TryGetValue(hardware, out var previous)
                ? previous.ConsecutiveFailures + 1
                : 1;
            TimeSpan delay = CalculateDelay(failures);
            _states[hardware] = new RetryState(failures, nowUtc + delay);
            return delay;
        }
    }

    public void RecordSuccess(TKey hardware)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        lock (_sync)
            _states.Remove(hardware);
    }

    public int GetConsecutiveFailures(TKey hardware)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        lock (_sync)
            return _states.TryGetValue(hardware, out var state) ? state.ConsecutiveFailures : 0;
    }

    public static TimeSpan CalculateDelay(int consecutiveFailures)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(consecutiveFailures, 1);
        int exponent = Math.Min(consecutiveFailures - 1, 5);
        double seconds = Math.Min(MaximumDelay.TotalSeconds, Math.Pow(2, exponent));
        return TimeSpan.FromSeconds(seconds);
    }

    private sealed record RetryState(int ConsecutiveFailures, DateTimeOffset NextAttemptUtc);
}
