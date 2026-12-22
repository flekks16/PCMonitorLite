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
    }

    [Fact]
    public void Snapshot_ReportsIncompleteWhenCollectionFactoryThrows()
    {
        SafeEnumerationResult<int> result=SafeEnumeration.Snapshot<int>(()=>throw new InvalidOperationException("collection unavailable"));

        Assert.False(result.IsComplete);
        Assert.Empty(result.Items);
    }

    [Fact]
    public void Snapshot_ReportsNullCollectionAsIncomplete()
    {
        SafeEnumerationResult<int> result=SafeEnumeration.Snapshot<int>(()=>null!);

        Assert.False(result.IsComplete);
        Assert.Empty(result.Items);
    }

    private static IEnumerable<int> ThrowAfterFirstItem()
    {
        yield return 7;
        throw new InvalidOperationException("enumeration interrupted");
    }
}
