using System.Threading.Channels;

namespace PCMonitorLite.Telemetry;

/// <summary>
/// Bounded background queue between the UI polling loop and persistent telemetry storage.
/// The writer does not own or dispose the supplied store; dispose this writer first so
/// accepted samples are drained, then dispose the store.
/// </summary>
public sealed class TelemetryWriter : IAsyncDisposable
{
    private readonly ITelemetryStore _store;
    private readonly Channel<IReadOnlyList<TelemetryWrite>> _queue;
    private readonly Task _workerTask;
    private readonly int _maxAttempts;
    private readonly object _disposeLock = new();
    private Task? _disposeTask;
    private long _droppedSampleCount;
    private long _failedSampleCount;
    private string? _lastError;
    private int _disposed;

    public TelemetryWriter(ITelemetryStore store, int queueCapacity = 16, int maxAttempts = 3)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentOutOfRangeException.ThrowIfLessThan(queueCapacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);

        _store = store;
        _maxAttempts = maxAttempts;
        _queue = Channel.CreateBounded<IReadOnlyList<TelemetryWrite>>(
            new BoundedChannelOptions(queueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });

        _workerTask = Task.Run(ProcessQueueAsync);
    }

    /// <summary>
    /// Number of samples rejected because the bounded queue was full.
    /// The caller should surface this counter in diagnostics/status UI.
    /// </summary>
    public long DroppedSampleCount => Interlocked.Read(ref _droppedSampleCount);

    /// <summary>
    /// Number of samples that could not be persisted after all retry attempts.
    /// </summary>
    public long FailedSampleCount => Interlocked.Read(ref _failedSampleCount);

    /// <summary>
    /// Most recent queue or persistence error. A successful write does not clear it.
    /// </summary>
    public string? LastError => Volatile.Read(ref _lastError);

    /// <summary>
    /// Copies and queues a complete polling snapshot without waiting for database I/O.
    /// Returns false if the bounded queue is full; rejected samples are counted.
    /// </summary>
    public bool TryEnqueueBatch(IReadOnlyCollection<TelemetryWrite> batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (batch.Count == 0)
            return true;

        var snapshot = batch.ToArray();
        if (_queue.Writer.TryWrite(snapshot))
            return true;

        Interlocked.Add(ref _droppedSampleCount, snapshot.Length);
        Volatile.Write(ref _lastError,
            $"Telemetry queue is full; {snapshot.Length} samples were rejected.");
        return false;
    }

    private async Task ProcessQueueAsync()
    {
        await foreach (var batch in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var persisted = false;

            for (var attempt = 1; attempt <= _maxAttempts; attempt++)
            {
                try
                {
                    await _store.SaveBatchAsync(batch).ConfigureAwait(false);
                    persisted = true;
                    break;
                }
                catch (Exception ex) when (attempt < _maxAttempts)
                {
                    Volatile.Write(ref _lastError,
                        $"Telemetry write attempt {attempt} failed: {ex.Message}");
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref _lastError,
                        $"Telemetry batch failed after {_maxAttempts} attempts: {ex.Message}");
                }
            }

            if (!persisted)
                Interlocked.Add(ref _failedSampleCount, batch.Count);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeLock)
        {
            _disposeTask ??= CompleteAndDrainAsync();
            return new ValueTask(_disposeTask);
        }
    }

    private async Task CompleteAndDrainAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _queue.Writer.TryComplete();
        await _workerTask.ConfigureAwait(false);
    }
}
