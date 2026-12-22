using System.Threading.Channels;

namespace PCMonitorLite.Telemetry;

/// <summary>
/// Bounded background queue between UI polling and persistent telemetry storage.
/// When the primary store is unavailable, accepted batches are durably staged in a bounded disk spool.
/// The caller should dispose this writer before disposing the store.
/// </summary>
public sealed class TelemetryWriter : IAsyncDisposable
{
    private readonly ITelemetryStore _store;
    private readonly TelemetrySpool? _spool;
    private readonly Channel<IReadOnlyList<TelemetryWrite>> _queue;
    private readonly Task _workerTask;
    private readonly int _maxAttempts;
    private readonly TimeSpan _recoveryRetryInterval;
    private readonly int _maxReplayBatchesPerCycle;
    private readonly object _disposeLock = new();
    private Task? _disposeTask;
    private long _droppedSampleCount;
    private long _failedSampleCount;
    private long _spoolFailureCount;
    private string? _lastError;
    private DateTime _nextStoreRetryUtc = DateTime.MinValue;
    private int _disposed;

    public TelemetryWriter(
        ITelemetryStore store,
        int queueCapacity = 16,
        int maxAttempts = 3,
        TelemetrySpool? spool = null,
        TimeSpan? recoveryRetryInterval = null,
        int maxReplayBatchesPerCycle = 8)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentOutOfRangeException.ThrowIfLessThan(queueCapacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxReplayBatchesPerCycle, 1);

        _store = store;
        _spool = spool;
        _maxAttempts = maxAttempts;
        _recoveryRetryInterval = recoveryRetryInterval ?? TimeSpan.FromSeconds(30);
        if (_recoveryRetryInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(recoveryRetryInterval));
        _maxReplayBatchesPerCycle = maxReplayBatchesPerCycle;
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

    public long DroppedSampleCount => Interlocked.Read(ref _droppedSampleCount);
    public long FailedSampleCount => Interlocked.Read(ref _failedSampleCount);
    public long SpoolFailureCount => Interlocked.Read(ref _spoolFailureCount);
    public int SpoolPendingBatchCount => _spool?.PendingBatchCount ?? 0;
    public long SpoolPendingBytes => _spool?.PendingBytes ?? 0;
    public string? LastError => Volatile.Read(ref _lastError);

    /// <summary>
    /// Copies and queues a complete polling snapshot without waiting for database or disk I/O.
    /// Each sample receives a stable event ID so replay after a crash cannot duplicate SQLite rows.
    /// </summary>
    public bool TryEnqueueBatch(IReadOnlyCollection<TelemetryWrite> batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (batch.Count == 0)
            return true;

        var snapshot = batch
            .Select(item => item.EventId == Guid.Empty ? item with { EventId = Guid.NewGuid() } : item)
            .ToArray();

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
            await ProcessBatchAsync(batch).ConfigureAwait(false);
    }

    private async Task ProcessBatchAsync(IReadOnlyList<TelemetryWrite> batch)
    {
        if (_spool is not null && _spool.PendingBatchCount > 0)
        {
            if (DateTime.UtcNow < _nextStoreRetryUtc)
            {
                PersistToSpool(batch);
                return;
            }

            bool backlogCleared = await ReplayPendingBatchesAsync().ConfigureAwait(false);
            if (!backlogCleared)
            {
                PersistToSpool(batch);
                return;
            }
        }

        if (await TrySaveWithRetriesAsync(batch).ConfigureAwait(false))
        {
            Volatile.Write(ref _lastError, null);
            return;
        }

        if (_spool is not null)
        {
            _nextStoreRetryUtc = DateTime.UtcNow + _recoveryRetryInterval;
            PersistToSpool(batch);
            return;
        }

        Interlocked.Add(ref _failedSampleCount, batch.Count);
    }

    private async Task<bool> TrySaveWithRetriesAsync(IReadOnlyCollection<TelemetryWrite> batch)
    {
        Exception? lastException = null;
        for (var attempt = 1; attempt <= _maxAttempts; attempt++)
        {
            try
            {
                await _store.SaveBatchAsync(batch).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                lastException = ex;
                if (attempt < _maxAttempts)
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt)).ConfigureAwait(false);
            }
        }

        Volatile.Write(ref _lastError,
            $"Telemetry batch failed after {_maxAttempts} attempts: {lastException?.Message ?? "unknown storage error"}");
        return false;
    }

    private async Task<bool> ReplayPendingBatchesAsync()
    {
        if (_spool is null)
            return true;

        int replayed = 0;
        while (_spool.PendingBatchCount > 0 && replayed < _maxReplayBatchesPerCycle)
        {
            TelemetrySpoolBatch? pending;
            try
            {
                pending = await _spool.ReadNextAsync().ConfigureAwait(false);
                if (pending is null)
                    return true;

                if (!await TrySaveWithRetriesAsync(pending.Writes).ConfigureAwait(false))
                {
                    _nextStoreRetryUtc = DateTime.UtcNow + _recoveryRetryInterval;
                    return false;
                }

                _spool.Remove(pending);
                replayed++;
            }
            catch (Exception ex)
            {
                _nextStoreRetryUtc = DateTime.UtcNow + _recoveryRetryInterval;
                Volatile.Write(ref _lastError,
                    $"Telemetry spool replay failed; { _spool.PendingBatchCount } batches remain: {ex.Message}");
                return false;
            }
        }

        return _spool.PendingBatchCount == 0;
    }

    private void PersistToSpool(IReadOnlyCollection<TelemetryWrite> batch)
    {
        string? error = null;
        if (_spool is not null && _spool.TryEnqueue(batch, out error))
            return;

        Interlocked.Add(ref _failedSampleCount, batch.Count);
        Interlocked.Increment(ref _spoolFailureCount);
        Volatile.Write(ref _lastError,
            error ?? "Telemetry spool is unavailable; the current batch could not be preserved.");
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
