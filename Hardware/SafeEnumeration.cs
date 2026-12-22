namespace PCMonitorLite.Hardware;

internal sealed record SafeEnumerationResult<T>(IReadOnlyList<T> Items,bool IsComplete,Exception? Error=null);
internal readonly record struct SafeEnumerationStatus(bool IsComplete,Exception? Error);

/// <summary>
/// Iterates an external collection without discarding items processed before a failure.
/// A failed factory, iterator, Current accessor, callback, or Dispose marks the operation incomplete.
/// </summary>
internal static class SafeEnumeration
{
    public static void RetainOnlyIfComplete<T>(
        HardwareUpdateRetryPolicy<T> retryPolicy,
        SafeEnumerationResult<T> snapshot) where T:class
    {
        ArgumentNullException.ThrowIfNull(retryPolicy);
        ArgumentNullException.ThrowIfNull(snapshot);
        if(snapshot.IsComplete)
            retryPolicy.RetainOnly(snapshot.Items);
    }

    public static SafeEnumerationStatus ForEach<T>(
        Func<IEnumerable<T>> getItems,
        Action<T> processItem)
    {
        ArgumentNullException.ThrowIfNull(getItems);
        ArgumentNullException.ThrowIfNull(processItem);

        try
        {
            IEnumerable<T> source=getItems();
            if(source is null)
                return new SafeEnumerationStatus(
                    false,
                    new InvalidOperationException("The collection factory returned null."));

            foreach(T item in source)
                processItem(item);

            return new SafeEnumerationStatus(true,null);
        }
        catch(Exception ex) when(ex is not OutOfMemoryException)
        {
            return new SafeEnumerationStatus(false,ex);
        }
    }

    public static SafeEnumerationResult<T> Snapshot<T>(Func<IEnumerable<T>> getItems)
    {
        ArgumentNullException.ThrowIfNull(getItems);
        var items=new List<T>();
        SafeEnumerationStatus status=ForEach(getItems,items.Add);
        return new SafeEnumerationResult<T>(items,status.IsComplete,status.Error);
    }
}
