using Microsoft.Data.Sqlite;
using PCMonitorLite.Telemetry;
using Xunit;

namespace PCMonitorLite.Tests;

public sealed class SqliteErrorClassifierTests
{
    [Theory]
    [InlineData(SqliteErrorClassifier.Busy, 5)]
    [InlineData(SqliteErrorClassifier.Locked, 6)]
    [InlineData(SqliteErrorClassifier.IoError, 10)]
    public void Classify_TransientErrors(int errorCode, int extendedCode)
    {
        Assert.Equal(
            SqliteFailureKind.Transient,
            SqliteErrorClassifier.Classify(errorCode, extendedCode));
    }

    [Theory]
    [InlineData(SqliteErrorClassifier.Full, 13)]
    [InlineData(SqliteErrorClassifier.ReadOnly, 8)]
    [InlineData(SqliteErrorClassifier.CannotOpen, 14)]
    [InlineData(SqliteErrorClassifier.Permission, 3)]
    [InlineData(SqliteErrorClassifier.Corrupt, 11)]
    [InlineData(SqliteErrorClassifier.NotDatabase, 26)]
    [InlineData(SqliteErrorClassifier.Constraint, 19)]
    [InlineData(SqliteErrorClassifier.Authorization, 23)]
    public void Classify_PermanentErrors(int errorCode, int extendedCode)
    {
        Assert.Equal(
            SqliteFailureKind.Permanent,
            SqliteErrorClassifier.Classify(errorCode, extendedCode));
    }

    [Fact]
    public void Classify_UsesPrimaryCodeFromExtendedResult()
    {
        // SQLITE_BUSY_RECOVERY (261) retains SQLITE_BUSY (5) in the low byte.
        Assert.Equal(
            SqliteFailureKind.Transient,
            SqliteErrorClassifier.Classify(SqliteErrorClassifier.Busy, 261));
    }

    [Fact]
    public void Classify_UnknownCodeRemainsUnknown()
    {
        Assert.Equal(SqliteFailureKind.Unknown, SqliteErrorClassifier.Classify(1, 1));
    }

    [Fact]
    public async Task Writer_PermanentSqliteFailureSkipsRetriesAndUsesSpool()
    {
        string directory = CreateTempDirectory();
        var spool = new TelemetrySpool(directory);
        var store = new FaultingStore(new SqliteException("database or disk is full", 13, 13));
        var writer = new TelemetryWriter(store, maxAttempts: 3, spool: spool);

        Assert.True(writer.TryEnqueueBatch(CreateBatch()));
        await WaitUntilAsync(() => spool.PendingBatchCount == 1);

        Assert.Equal(1, store.SaveCalls);
        Assert.Equal(1, writer.PermanentSqliteFailureCount);
        Assert.Equal(0, writer.TransientSqliteFailureCount);
        Assert.Equal(0, writer.FailedSampleCount);

        await writer.DisposeAsync();
        await store.DisposeAsync();
    }

    [Fact]
    public async Task Writer_TransientSqliteFailureUsesBoundedRetriesThenSpool()
    {
        string directory = CreateTempDirectory();
        var spool = new TelemetrySpool(directory);
        var store = new FaultingStore(new SqliteException("disk I/O error", 10, 10));
        var writer = new TelemetryWriter(store, maxAttempts: 3, spool: spool);

        Assert.True(writer.TryEnqueueBatch(CreateBatch()));
        await WaitUntilAsync(() => spool.PendingBatchCount == 1);

        Assert.Equal(3, store.SaveCalls);
        Assert.Equal(0, writer.PermanentSqliteFailureCount);
        Assert.Equal(3, writer.TransientSqliteFailureCount);
        Assert.Equal(0, writer.FailedSampleCount);

        await writer.DisposeAsync();
        await store.DisposeAsync();
    }


    [Fact]
    public async Task Writer_BusySqliteFailureDoesNotRepeatProviderManagedTimeout()
    {
        string directory = CreateTempDirectory();
        var spool = new TelemetrySpool(directory);
        var store = new FaultingStore(new SqliteException("database is locked", 6, 6));
        var writer = new TelemetryWriter(store, maxAttempts: 3, spool: spool);

        Assert.True(writer.TryEnqueueBatch(CreateBatch()));
        await WaitUntilAsync(() => spool.PendingBatchCount == 1);

        Assert.Equal(1, store.SaveCalls);
        Assert.Equal(1, writer.TransientSqliteFailureCount);
        Assert.Equal(0, writer.PermanentSqliteFailureCount);
        Assert.Equal(0, writer.FailedSampleCount);
        Assert.Contains("busy or locked", writer.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("after 3 attempts", writer.LastError, StringComparison.OrdinalIgnoreCase);

        await writer.DisposeAsync();
        await store.DisposeAsync();
    }

    private static IReadOnlyCollection<TelemetryWrite> CreateBatch()
        => new[]
        {
            new TelemetryWrite(
                new TelemetryMetricDefinition("cpu.load", "cpu.load", "CPU", "Load", "%"),
                new TelemetrySample(DateTimeOffset.UtcNow, 42, TelemetryValueStatus.Available))
        };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "PCMonitorLite.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class FaultingStore(SqliteException failure) : ITelemetryStore
    {
        private int _saveCalls;
        public int SaveCalls => Volatile.Read(ref _saveCalls);

        public Task InitializeAsync(CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task SaveBatchAsync(
            IReadOnlyCollection<TelemetryWrite> batch,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _saveCalls);
            throw failure;
        }

        public Task<IReadOnlyList<TelemetryMetricDefinition>> ReadMetricDefinitionsAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TelemetryMetricDefinition>>(Array.Empty<TelemetryMetricDefinition>());

        public Task<IReadOnlyList<TelemetrySample>> ReadSamplesAsync(
            string metricId,
            DateTimeOffset fromUtc,
            DateTimeOffset toUtc,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TelemetrySample>>(Array.Empty<TelemetrySample>());

        public Task<int> DeleteSamplesBeforeAsync(
            DateTimeOffset cutoffUtc,
            CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
