using PCMonitorLite.Hardware;
using Xunit;

namespace PCMonitorLite.Tests;

public sealed class SafeEnumerationTests
{
    [Fact]
    public void ForEach_VisitsAllItemsWhenEnumerationCompletes()
    {
        var items=new List<int>();
        SafeEnumerationStatus status=SafeEnumeration.ForEach(()=>new[]{1,2,3},items.Add);

        Assert.True(status.IsComplete);
        Assert.Null(status.Error);
        Assert.Equal(new[]{1,2,3},items);
    }

    [Fact]
    public void ForEach_PreservesItemsYieldedBeforeEnumeratorThrows()
    {
        var items=new List<int>();
        SafeEnumerationStatus status=SafeEnumeration.ForEach<int>(()=>ThrowAfterFirstItem(),items.Add);

        Assert.False(status.IsComplete);
        Assert.IsType<InvalidOperationException>(status.Error);
        Assert.Equal(new[]{7},items);
    }

    [Fact]
    public void ForEach_ReportsIncompleteWhenCollectionFactoryThrows()
    {
        SafeEnumerationStatus status=SafeEnumeration.ForEach<int>(
            ()=>throw new InvalidOperationException("collection unavailable"),
            _=>{});

        Assert.False(status.IsComplete);
        Assert.IsType<InvalidOperationException>(status.Error);
    }

    [Fact]
    public void ForEach_ReportsNullCollectionAsIncomplete()
    {
        SafeEnumerationStatus status=SafeEnumeration.ForEach<int>(()=>null!,_=>{});

        Assert.False(status.IsComplete);
        Assert.IsType<InvalidOperationException>(status.Error);
    }

    [Fact]
    public void ForEach_PreservesEarlierItemsWhenCallbackThrows()
    {
        var items=new List<int>();
        SafeEnumerationStatus status=SafeEnumeration.ForEach(
            ()=>new[]{1,2,3},
            item=>
            {
                if(item==2)throw new InvalidOperationException("processing failed");
                items.Add(item);
            });

        Assert.False(status.IsComplete);
        Assert.IsType<InvalidOperationException>(status.Error);
        Assert.Equal(new[]{1},items);
    }

    [Fact]
    public void RetainOnlyIfComplete_PreservesRetryStateWhenSnapshotIsIncomplete()
    {
        var policy=new HardwareUpdateRetryPolicy<object>();
        object previouslyFailed=new();
        object currentlyVisible=new();
        DateTimeOffset now=DateTimeOffset.UtcNow;
        policy.RecordFailure(previouslyFailed,now);

        SafeEnumeration.RetainOnlyIfComplete(policy,new[]{currentlyVisible},false);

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

        SafeEnumeration.RetainOnlyIfComplete(policy,new[]{attached},true);

        Assert.Equal(0,policy.GetConsecutiveFailures(detached));
    }
}
