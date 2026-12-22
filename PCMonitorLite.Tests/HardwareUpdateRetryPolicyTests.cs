using PCMonitorLite.Hardware;
using Xunit;

namespace PCMonitorLite.Tests;

public sealed class HardwareUpdateRetryPolicyTests
{
    [Fact]
    public void RetainOnly_RemovesRetryStateForDetachedHardwareInstances()
    {
        var policy = new HardwareUpdateRetryPolicy<object>();
        object attached = new();
        object detached = new();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        policy.RecordFailure(attached, now);
        policy.RecordFailure(detached, now);

        policy.RetainOnly(new[] { attached });

        Assert.Equal(1, policy.GetConsecutiveFailures(attached));
        Assert.Equal(0, policy.GetConsecutiveFailures(detached));
        Assert.True(policy.ShouldAttempt(detached, now));
    }

    [Fact]
    public void RetainOnly_UsesReferenceIdentity()
    {
        var policy = new HardwareUpdateRetryPolicy<EqualHardware>();
        var first = new EqualHardware();
        var second = new EqualHardware();

        policy.RecordFailure(first, DateTimeOffset.UtcNow);
        policy.RetainOnly(new[] { second });

        Assert.Equal(0, policy.GetConsecutiveFailures(first));
    }

    private sealed class EqualHardware
    {
        public override bool Equals(object? obj) => obj is EqualHardware;
        public override int GetHashCode() => 1;
    }

    [Fact]
    public void RetryDelay_UsesBoundedExponentialBackoff()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), HardwareUpdateRetryPolicy<object>.CalculateDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(2), HardwareUpdateRetryPolicy<object>.CalculateDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(4), HardwareUpdateRetryPolicy<object>.CalculateDelay(3));
        Assert.Equal(TimeSpan.FromSeconds(8), HardwareUpdateRetryPolicy<object>.CalculateDelay(4));
        Assert.Equal(TimeSpan.FromSeconds(16), HardwareUpdateRetryPolicy<object>.CalculateDelay(5));
        Assert.Equal(TimeSpan.FromSeconds(30), HardwareUpdateRetryPolicy<object>.CalculateDelay(6));
        Assert.Equal(TimeSpan.FromSeconds(30), HardwareUpdateRetryPolicy<object>.CalculateDelay(7));
    }

    [Fact]
    public void FailedHardware_IsSkippedUntilItsRetryTime()
    {
        var policy = new HardwareUpdateRetryPolicy<object>();
        object hardware = new();
        DateTimeOffset start = DateTimeOffset.UtcNow;

        Assert.True(policy.ShouldAttempt(hardware, start));

        TimeSpan delay = policy.RecordFailure(hardware, start);
        Assert.Equal(TimeSpan.FromSeconds(1), delay);
        Assert.False(policy.ShouldAttempt(hardware, start.AddMilliseconds(999)));
        Assert.True(policy.ShouldAttempt(hardware, start.AddSeconds(1)));
        Assert.Equal(1, policy.GetConsecutiveFailures(hardware));
    }

    [Fact]
    public void RepeatedFailure_IncreasesDelayAfterEachEligibleRetry()
    {
        var policy = new HardwareUpdateRetryPolicy<object>();
        object hardware = new();
        DateTimeOffset start = DateTimeOffset.UtcNow;

        Assert.Equal(TimeSpan.FromSeconds(1), policy.RecordFailure(hardware, start));
        Assert.False(policy.ShouldAttempt(hardware, start.AddMilliseconds(500)));
        Assert.True(policy.ShouldAttempt(hardware, start.AddSeconds(1)));

        Assert.Equal(TimeSpan.FromSeconds(2), policy.RecordFailure(hardware, start.AddSeconds(1)));
        Assert.False(policy.ShouldAttempt(hardware, start.AddSeconds(2)));
        Assert.True(policy.ShouldAttempt(hardware, start.AddSeconds(3)));
    }

    [Fact]
    public void Success_ResetsFailureCountAndRetrySchedule()
    {
        var policy = new HardwareUpdateRetryPolicy<object>();
        object hardware = new();
        DateTimeOffset start = DateTimeOffset.UtcNow;

        policy.RecordFailure(hardware, start);
        policy.RecordFailure(hardware, start.AddSeconds(1));
        Assert.Equal(2, policy.GetConsecutiveFailures(hardware));

        policy.RecordSuccess(hardware);

        Assert.Equal(0, policy.GetConsecutiveFailures(hardware));
        Assert.True(policy.ShouldAttempt(hardware, start.AddSeconds(1)));
    }

    [Fact]
    public void RetryState_IsIndependentForEachHardwareInstance()
    {
        var policy = new HardwareUpdateRetryPolicy<object>();
        object first = new();
        object second = new();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        policy.RecordFailure(first, now);

        Assert.False(policy.ShouldAttempt(first, now));
        Assert.True(policy.ShouldAttempt(second, now));
    }
}
