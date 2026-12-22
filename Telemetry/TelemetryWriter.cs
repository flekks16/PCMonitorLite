using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace PCMonitorLite.Telemetry;

/// <summary>
/// Bounded background queue between UI polling and persistent telemetry storage.
/// When the primary store is unavailable, accepted batches are durably staged in a bounded disk spool.
/// The caller should dispose this writer before disposing the store.
/// </summary>
public sealed class TelemetryWriter : IAsyncDisposable
{
    private readonly ITelemetryStore _store;
    private TelemetrySpool? _spool;
    private readonly Channel<IReadOnlyList<TelemetryWrite>> _queue;
    private readonly Task _workerTask;
    private readonly int _maxAttempts;
    private readonly TimeSpan _recoveryRetryInterval;
    private readonly int _maxReplayBatchesPerCycle;
    private readonly object _disposeLock = new();
    private readonly object _stateLock = new();
    private readonly CancellationTokenSource _shutdownCancellation = new();
    private Task? _disposeTask;
    private Task<TelemetryWriterShutdownResult>? _shutdownTask;
    private IReadOnlyList<TelemetryWrite>? _currentBatch;
    private int _emergencyShutdown;
    private long _droppedSampleCount;
    private long _failedSampleCount;
    private long _spoolFailureCount;
    private long _transientSqliteFailureCount;
    private long _permanentSqliteFailureCount;
    private long _unknownSqliteFailureCount;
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
    public long TransientSqliteFailureCount => Interlocked.Read(ref _transientSqliteFailureCount);
    public long PermanentSqliteFailureCount => Interlocked.Read(ref _permanentSqliteFailureCount);
    public long UnknownSqliteFailureCount => Interlocked.Read(ref _unknownSqliteFailureCount);
    public int SpoolPendingBatchCount => Volatile.Read(ref _spool)?.PendingBatchCount ?? 0;
    public long SpoolPendingBytes => Volatile.Read(ref _spool)?.PendingBytes ?? 0;
    public int SpoolQuarantinedBatchCount => Volatile.Read(ref _spool)?.QuarantinedBatchCount ?? 0;
    public int SpoolStartupRecoveryFailureCount => Volatile.Read(ref _spool)?.StartupRecoveryFailureCount ?? 0;
    public string? LastError => Volatile.Read(ref _lastError);
    public bool IsWorkerStopped => _workerTask.IsCompleted;

    /// <summary>
    /// Attaches a disk spool after startup when the directory becomes available.
    /// The spool can only be attached once and never replaced while the writer is running.
    /// </summary>
    public bool TryAttachSpool(TelemetrySpool spool)
    {
        ArgumentNullException.ThrowIfNull(spool);
        lock (_disposeLock)
        {
            if (_shutdownTask is not null)
                return false;
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return Interlocked.CompareExchange(ref _spool, spool, null) is null;
        }
    }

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

        var snapshot = new TelemetryWrite[batch.Count];
        int index = 0;
        foreach (var item in batch)
        {
            snapshot[index++] = item.EventId == Guid.Empty
                ? item with { EventId = Guid.NewGuid() }
                : item;
        }

        if (_queue.Writer.TryWrite(snapshot))
            return true;

        Interlocked.Add(ref _droppedSampleCount, snapshot.Length);
        Volatile.Write(ref _lastError,
            $"Telemetry queue is full; {snapshot.Length} samples were rejected.");
        return false;
    }

    private async Task ProcessQueueAsync()
    {
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            IReadOnlyList<TelemetryWrite>? batch;
            lock (_stateLock)
            {
                if (Volatile.Read(ref _emergencyShutdown) != 0)
                    return;
                if (!_queue.Reader.TryRead(out batch))
                    continue;
                _currentBatch = batch;
            }

            try
            {
                await ProcessBatchAsync(batch).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _lastError, "Telemetry worker encountered an unexpected error: " + ex.Message);
                if (Volatile.Read(ref _emergencyShutdown) == 0)
                    PersistToSpool(batch);
            }
            finally
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_currentBatch, batch))
                        _currentBatch = null;
                }
            }
        }
    }

    private async Task ProcessBatchAsync(IReadOnlyList<TelemetryWrite> batch)
    {
        var spool = Volatile.Read(ref _spool);
        if (spool is not null && spool.PendingBatchCount > 0)
        {
            if (DateTime.UtcNow < _nextStoreRetryUtc)
            {
                PersistToSpool(batch);
                return;
            }

            bool backlogCleared = await ReplayPendingBatchesAsync(_shutdownCancellation.Token).ConfigureAwait(false);
            if (Volatile.Read(ref _emergencyShutdown) != 0)
                return;
            if (!backlogCleared)
            {
                PersistToSpool(batch);
                return;
            }
        }

        if (await TrySaveWithRetriesAsync(batch, _shutdownCancellation.Token).ConfigureAwait(false))
        {
            Volatile.Write(ref _lastError, null);
            return;
        }

        if (Volatile.Read(ref _emergencyShutdown) != 0)
            return;

        if (Volatile.Read(ref _spool) is not null)
        {
            _nextStoreRetryUtc = DateTime.UtcNow + _recoveryRetryInterval;
            PersistToSpool(batch);
            return;
        }

        Interlocked.Add(ref _failedSampleCount, batch.Count);
    }

    private async Task<bool> TrySaveWithRetriesAsync(
        IReadOnlyCollection<TelemetryWrite> batch,
        CancellationToken cancellationToken)
    {
        Exception? lastException = null;
        for (var attempt = 1; attempt <= _maxAttempts; attempt++)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await _store.SaveBatchAsync(batch, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    return false;

                lastException = ex;
                if (ex is SqliteException sqliteException)
                {
                    var failureKind = SqliteErrorClassifier.Classify(
                        sqliteException.SqliteErrorCode,
                        sqliteException.SqliteExtendedErrorCode);

                    if (failureKind == SqliteFailureKind.Permanent)
                    {
                        Interlocked.Increment(ref _permanentSqliteFailureCount);
                        Volatile.Write(ref _lastError,
                            $"Permanent SQLite failure (code {sqliteException.SqliteErrorCode}, extended {sqliteException.SqliteExtendedErrorCode}): {sqliteException.Message}");
                        break;
                    }

                    if (failureKind == SqliteFailureKind.Transient)
                    {
                        Interlocked.Increment(ref _transientSqliteFailureCount);
                        if (SqliteErrorClassifier.IsBusyOrLocked(
                            sqliteException.SqliteErrorCode,
                            sqliteException.SqliteExtendedErrorCode))
                        {
                            // Microsoft.Data.Sqlite already retries BUSY/LOCKED internally
                            // until DefaultTimeout. Do not stack another full retry cycle on top.
                            Volatile.Write(ref _lastError,
                                $"SQLite remained busy or locked after the provider timeout: {sqliteException.Message}");
                            break;
                        }
                    }
                    else
                    {
                        Interlocked.Increment(ref _unknownSqliteFailureCount);
                    }
                }

                if (attempt < _maxAttempts)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return false;
                    }
                }
            }
        }

        bool providerManagedBusy = lastException is SqliteException busyException
            && SqliteErrorClassifier.IsBusyOrLocked(
                busyException.SqliteErrorCode,
                busyException.SqliteExtendedErrorCode);
        bool permanentSqliteFailure = lastException is SqliteException permanentException
            && SqliteErrorClassifier.Classify(
                permanentException.SqliteErrorCode,
                permanentException.SqliteExtendedErrorCode) == SqliteFailureKind.Permanent;

        if (!providerManagedBusy && !permanentSqliteFailure)
        {
            Volatile.Write(ref _lastError,
                $"Telemetry batch failed after {_maxAttempts} attempts: {lastException?.Message ?? "unknown storage error"}");
        }
        return false;
    }

    private async Task<bool> ReplayPendingBatchesAsync(CancellationToken cancellationToken)
    {
        var spool = Volatile.Read(ref _spool);
        if (spool is null)
            return true;

        int replayed = 0;
        while (spool.PendingBatchCount > 0 && replayed < _maxReplayBatchesPerCycle)
        {
            TelemetrySpoolBatch? pending;
            try
            {
                pending = await spool.ReadNextAsync(cancellationToken).ConfigureAwait(false);
                if (pending is null)
                    return spool.PendingBatchCount == 0;

                if (!await TrySaveWithRetriesAsync(pending.Writes, cancellationToken).ConfigureAwait(false))
                {
                    _nextStoreRetryUtc = DateTime.UtcNow + _recoveryRetryInterval;
                    return false;
                }

                spool.Remove(pending);
                replayed++;
            }
            catch (TelemetrySpoolCorruptBatchException ex)
            {
                replayed++;
                Volatile.Write(ref _lastError,
                    $"Corrupt telemetry batch {ex.Sequence} was quarantined; continuing spool replay.");
            }
            catch (TelemetrySpoolQuarantineException ex)
            {
                replayed++;
                Volatile.Write(ref _lastError,
                    $"Corrupt telemetry batch {ex.Sequence} could not be quarantined because the quarantine folder is unavailable. The original file was retained; continuing with later batches.");
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    return false;
                _nextStoreRetryUtc = DateTime.UtcNow + _recoveryRetryInterval;
                Volatile.Write(ref _lastError,
                    $"Telemetry spool replay failed; {spool.PendingBatchCount} batches remain: {ex.Message}");
                return false;
            }
        }

        return spool.PendingBatchCount == 0;
    }

    private void PersistToSpool(IReadOnlyCollection<TelemetryWrite> batch)
    {
        string? error = null;
        var spool = Volatile.Read(ref _spool);
        if (spool is not null && spool.TryEnqueue(batch, out error))
            return;

        Interlocked.Add(ref _failedSampleCount, batch.Count);
        Interlocked.Increment(ref _spoolFailureCount);
        Volatile.Write(ref _lastError,
            error ?? "Telemetry spool is unavailable; the current batch could not be preserved.");
    }

    /// <summary>
    /// Completes the queue within a bounded grace period. If the worker cannot drain in time,
    /// its in-flight and queued batches are copied to the durable spool before the caller may exit.
    /// The caller must not dispose the store while IsWorkerStopped is false.
    /// </summary>
    public Task<TelemetryWriterShutdownResult> ShutdownAsync(
        TimeSpan gracefulTimeout,
        TimeSpan emergencySpoolTimeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(gracefulTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(emergencySpoolTimeout, TimeSpan.Zero);

        lock (_disposeLock)
        {
            _shutdownTask ??= ShutdownCoreAsync(gracefulTimeout, emergencySpoolTimeout);
            return _shutdownTask;
        }
    }

    private async Task<TelemetryWriterShutdownResult> ShutdownCoreAsync(
        TimeSpan gracefulTimeout,
        TimeSpan emergencySpoolTimeout)
    {
        Interlocked.Exchange(ref _disposed, 1);
        _queue.Writer.TryComplete();

        try
        {
            await _workerTask.WaitAsync(gracefulTimeout).ConfigureAwait(false);
            return new TelemetryWriterShutdownResult(
                GracefulDrainCompleted: true,
                EmergencySpoolCompleted: true,
                WorkerStopped: true,
                EmergencySpoolBatchCount: 0,
                FailedSampleCount: FailedSampleCount);
        }
        catch (TimeoutException)
        {
            // The worker is blocked or taking longer than the graceful shutdown budget.
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _lastError, "Telemetry worker stopped unexpectedly: " + ex.Message);
        }

        List<IReadOnlyList<TelemetryWrite>> pendingBatches = new();
        lock (_stateLock)
        {
            Interlocked.Exchange(ref _emergencyShutdown, 1);
            if (_currentBatch is not null)
                pendingBatches.Add(_currentBatch);

            while (_queue.Reader.TryRead(out var queuedBatch))
                pendingBatches.Add(queuedBatch);
        }

        try
        {
            _shutdownCancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The writer is already shutting down.
        }

        var spool = Volatile.Read(ref _spool);
        bool spoolCompleted = pendingBatches.Count == 0 || spool is not null;
        if (spool is null && pendingBatches.Count > 0)
        {
            foreach (var batch in pendingBatches)
            {
                Interlocked.Add(ref _failedSampleCount, batch.Count);
                Interlocked.Increment(ref _spoolFailureCount);
            }
            Volatile.Write(ref _lastError,
                "Emergency shutdown could not preserve telemetry because the disk spool is unavailable.");
        }
        else if (spool is not null)
        {
            long failedBeforeSpooling = FailedSampleCount;
            long spoolFailuresBefore = SpoolFailureCount;
            // Use a dedicated thread for the rare emergency path so a saturated thread pool
            // cannot prevent the final disk-spool attempt from starting.
            Task spoolTask = Task.Factory.StartNew(
                () =>
                {
                    foreach (var batch in pendingBatches)
                        PersistToSpool(batch);
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            try
            {
                await spoolTask.WaitAsync(emergencySpoolTimeout).ConfigureAwait(false);
                spoolCompleted = FailedSampleCount == failedBeforeSpooling
                    && SpoolFailureCount == spoolFailuresBefore;
                if (!spoolCompleted)
                    Volatile.Write(ref _lastError, "One or more telemetry batches could not be preserved in the emergency spool.");
            }
            catch (TimeoutException)
            {
                spoolCompleted = false;
                Volatile.Write(ref _lastError,
                    "Emergency telemetry spool exceeded its shutdown time budget.");
            }
            catch (Exception ex)
            {
                spoolCompleted = false;
                Volatile.Write(ref _lastError, "Emergency telemetry spool failed: " + ex.Message);
            }
        }

        return new TelemetryWriterShutdownResult(
            GracefulDrainCompleted: false,
            EmergencySpoolCompleted: spoolCompleted,
            WorkerStopped: _workerTask.IsCompleted,
            EmergencySpoolBatchCount: pendingBatches.Count,
            FailedSampleCount: FailedSampleCount);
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

public sealed record TelemetryWriterShutdownResult(
    bool GracefulDrainCompleted,
    bool EmergencySpoolCompleted,
    bool WorkerStopped,
    int EmergencySpoolBatchCount,
    long FailedSampleCount);
