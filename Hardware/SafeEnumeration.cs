namespace PCMonitorLite.Hardware;

internal readonly record struct SafeEnumerationStatus(bool IsComplete,Exception? Error);

/// <summary>
/// Iterates an external collection without discarding items processed before a failure.
/// A failed factory, iterator, Current accessor, callback, or Dispose marks the operation incomplete.
/// </summary>
internal static class SafeEnumeration
{
    public static void RetainOnlyIfComplete<T>(
        HardwareUpdateRetryPolicy<T> retryPolicy,
        IEnumerable<T> activeItems,
        bool isComplete) where T:class
    {
        ArgumentNullException.ThrowIfNull(retryPolicy);
        ArgumentNullException.ThrowIfNull(activeItems);
        if(isComplete)
            retryPolicy.RetainOnly(activeItems);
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
}
