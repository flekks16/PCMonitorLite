using PCMonitorLite.Hardware;
using Xunit;

namespace PCMonitorLite.Tests;

public sealed class SafeEnumerationTests
{
    [Fact]
    public void Snapshot_ReturnsAllItemsWhenEnumerationCompletes()
    {
        SafeEnumerationResult<int> result=SafeEnumeration.Snapshot(()=>new[]{1,2,3});

        Assert.True(result.IsComplete);
        Assert.Equal(new[]{1,2,3},result.Items);
    }

    [Fact]
    public void Snapshot_PreservesItemsYieldedBeforeEnumeratorThrows()
    {
        SafeEnumerationResult<int> result=SafeEnumeration.Snapshot<int>(()=>ThrowAfterFirstItem());

        Assert.False(result.IsComplete);
        Assert.Equal(new[]{7},result.Items);
        Assert.IsType<InvalidOperationException>(result.Error);
    }

    [Fact]
    public void Snapshot_ReportsIncompleteWhenCollectionFactoryThrows()
    {
        SafeEnumerationResult<int> result=SafeEnumeration.Snapshot<int>(()=>throw new InvalidOperationException("collection unavailable"));

        Assert.False(result.IsComplete);
        Assert.Empty(result.Items);
        Assert.IsType<InvalidOperationException>(result.Error);
    }

    [Fact]
    public void Snapshot_ReportsNullCollectionAsIncomplete()
    {
        SafeEnumerationResult<int> result=SafeEnumeration.Snapshot<int>(()=>null!);

        Assert.False(result.IsComplete);
        Assert.Empty(result.Items);
        Assert.IsType<InvalidOperationException>(result.Error);
    }

    private static IEnumerable<int> ThrowAfterFirstItem()
    {
        yield return 7;
        throw new InvalidOperationException("enumeration interrupted");
    }

    [Fact]
    public void RetainOnlyIfComplete_PreservesRetryStateWhenSnapshotIsIncomplete()
    {
        var policy=new HardwareUpdateRetryPolicy<object>();
        object previouslyFailed=new();
        object currentlyVisible=new();
        DateTimeOffset now=DateTimeOffset.UtcNow;
        policy.RecordFailure(previouslyFailed,now);

        SafeEnumeration.RetainOnlyIfComplete(
            policy,
            new SafeEnumerationResult<object>(new[]{currentlyVisible},false));

        Assert.Equal(1,policy.GetConsecutiveFailures(previouslyFailed));
        Assert.Equal(0,policy.GetConsecutiveFailures(currentlyVisible));
    }

    [Fact]
    public void RetainOnlyIfComplete_RemovesDetachedRetryStateWhenSnapshotIsComplete()
    {
        var policy=new HardwareUpdateRetryPolicy<object>();
        object attached=new();
        object detached=new();
        policy.RecordFailure(detached,DateTimeOffset.UtcNow);

        SafeEnumeration.RetainOnlyIfComplete(
            policy,
            new SafeEnumerationResult<object>(new[]{attached},true));

        Assert.Equal(0,policy.GetConsecutiveFailures(detached));
    }
}
