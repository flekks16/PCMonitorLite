namespace PCMonitorLite.Hardware;

internal sealed record SafeEnumerationResult<T>(IReadOnlyList<T> Items,bool IsComplete);

/// <summary>
/// Materializes an external collection without discarding items yielded before a failure.
/// A failed factory, iterator, Current accessor, or Dispose marks the snapshot incomplete.
/// </summary>
internal static class SafeEnumeration
{
    public static SafeEnumerationResult<T> Snapshot<T>(Func<IEnumerable<T>> getItems)
    {
        ArgumentNullException.ThrowIfNull(getItems);
        var items=new List<T>();
        try
        {
            IEnumerable<T> source=getItems();
            if(source is null)
                return new SafeEnumerationResult<T>(items,false);

            foreach(T item in source)
                items.Add(item);

            return new SafeEnumerationResult<T>(items,true);
        }
        catch(Exception)
        {
            return new SafeEnumerationResult<T>(items,false);
        }
    }
}
