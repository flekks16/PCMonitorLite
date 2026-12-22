using PCMonitorLite.Telemetry;
using Xunit;

namespace PCMonitorLite.Tests;

public sealed class SqliteTelemetryStoreTests
{
    [Fact]
    public async Task SaveBatch_UnchangedMetricMetadata_DoesNotIssueRedundantUpdates()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        await using var store = new SqliteTelemetryStore(databasePath);
        await store.InitializeAsync();

        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE DefinitionUpdateAudit (UpdateCount INTEGER NOT NULL);
                INSERT INTO DefinitionUpdateAudit VALUES (0);
                CREATE TRIGGER CountMetricDefinitionUpdates
                AFTER UPDATE ON MetricDefinitions
                BEGIN
                    UPDATE DefinitionUpdateAudit SET UpdateCount = UpdateCount + 1;
                END;
                """;
            await command.ExecuteNonQueryAsync();
        }

        var metric = new TelemetryMetricDefinition(
            "cpu/package/temp", "cpu/package/temp", "CPU", "CPU Package", "°C");
        var start = DateTimeOffset.UtcNow;

        await store.SaveBatchAsync(new[]
        {
            new TelemetryWrite(metric, new TelemetrySample(start, 50, TelemetryValueStatus.Available))
        });
        await store.SaveBatchAsync(new[]
        {
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(1), 51, TelemetryValueStatus.Available))
        });
        await store.SaveBatchAsync(new[]
        {
            new TelemetryWrite(metric with { DisplayName = "CPU Package Temperature" },
                new TelemetrySample(start.AddSeconds(2), 52, TelemetryValueStatus.Available))
        });

        await using var auditConnection = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = databasePath }.ToString());
        await auditConnection.OpenAsync();
        await using var auditCommand = auditConnection.CreateCommand();
        auditCommand.CommandText = "SELECT UpdateCount FROM DefinitionUpdateAudit;";
        long updates = (long)(await auditCommand.ExecuteScalarAsync())!;

        Assert.Equal(1, updates);
    }

    [Fact]
    public async Task SaveAndReadBatch_PreservesValuesNullStatusesAndOrder()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        await using var store = new SqliteTelemetryStore(databasePath);
        await store.InitializeAsync();

        var metric = new TelemetryMetricDefinition(
            "cpu/package/temp", "cpu/package/temp", "CPU", "CPU Package", "°C");
        var firstTime = DateTimeOffset.UtcNow.AddSeconds(-2);
        var secondTime = DateTimeOffset.UtcNow.AddSeconds(-1);
        await store.SaveBatchAsync(new[]
        {
            new TelemetryWrite(metric, new TelemetrySample(firstTime, 54.5, TelemetryValueStatus.Available)),
            new TelemetryWrite(metric, new TelemetrySample(secondTime, null, TelemetryValueStatus.TemporarilyUnavailable))
        });

        var samples = await store.ReadSamplesAsync(
            metric.MetricId, firstTime.AddSeconds(-1), secondTime.AddSeconds(1));

        Assert.Equal(2, samples.Count);
        Assert.Equal(54.5, samples[0].Value);
        Assert.Equal(TelemetryValueStatus.Available, samples[0].Status);
        Assert.Null(samples[1].Value);
        Assert.Equal(TelemetryValueStatus.TemporarilyUnavailable, samples[1].Status);
        Assert.Equal(firstTime.ToUnixTimeMilliseconds(), samples[0].TimestampUtc.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task ReadMetricDefinitions_AfterReopen_RestoresLatestMetadata()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        var originalMetric = new TelemetryMetricDefinition(
            "cpu/0/temperature/0", "cpu/0/temperature/0", "Cpu", "CPU Package", "°C");
        var updatedMetric = originalMetric with { DisplayName = "CPU Package Temperature" };

        await using (var firstStore = new SqliteTelemetryStore(databasePath))
        {
            await firstStore.InitializeAsync();
            await firstStore.SaveBatchAsync(new[]
            {
                new TelemetryWrite(originalMetric,
                    new TelemetrySample(DateTimeOffset.UtcNow, 55, TelemetryValueStatus.Available))
            });
            await firstStore.SaveBatchAsync(new[]
            {
                new TelemetryWrite(updatedMetric,
                    new TelemetrySample(DateTimeOffset.UtcNow.AddSeconds(1), 56, TelemetryValueStatus.Available))
            });
        }

        await using var reopenedStore = new SqliteTelemetryStore(databasePath);
        await reopenedStore.InitializeAsync();
        var definitions = await reopenedStore.ReadMetricDefinitionsAsync();

        var restored = Assert.Single(definitions);
        Assert.Equal(updatedMetric.MetricId, restored.MetricId);
        Assert.Equal(updatedMetric.MetricKey, restored.MetricKey);
        Assert.Equal(updatedMetric.Component, restored.Component);
        Assert.Equal(updatedMetric.DisplayName, restored.DisplayName);
        Assert.Equal(updatedMetric.Unit, restored.Unit);

        var samples = await reopenedStore.ReadSamplesAsync(
            updatedMetric.MetricId,
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddMinutes(1));

        Assert.Equal(2, samples.Count);
        Assert.Equal(55, samples[0].Value);
        Assert.Equal(56, samples[1].Value);
        Assert.All(samples, sample => Assert.Equal(TelemetryValueStatus.Available, sample.Status));
    }

    [Fact]
    public async Task SaveBatch_RepeatedUnavailableStatus_StoresSixtySecondHeartbeats()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        await using var store = new SqliteTelemetryStore(databasePath);
        await store.InitializeAsync();

        var metric = new TelemetryMetricDefinition(
            "sensor/test", "sensor/test", "Test", "Test sensor", "unit");
        var start = DateTimeOffset.UtcNow;
        await store.SaveBatchAsync(new[]
        {
            new TelemetryWrite(metric, new TelemetrySample(start, null, TelemetryValueStatus.NotDetected)),
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(1), null, TelemetryValueStatus.NotDetected)),
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(59), null, TelemetryValueStatus.NotDetected)),
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(60), null, TelemetryValueStatus.NotDetected)),
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(119), null, TelemetryValueStatus.NotDetected)),
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(120), null, TelemetryValueStatus.NotDetected))
        });

        var samples = await store.ReadSamplesAsync(metric.MetricId, start.AddSeconds(-1), start.AddSeconds(121));

        Assert.Equal(new[]
        {
            start.ToUnixTimeMilliseconds(),
            start.AddSeconds(60).ToUnixTimeMilliseconds(),
            start.AddSeconds(120).ToUnixTimeMilliseconds()
        }, samples.Select(sample => sample.TimestampUtc.ToUnixTimeMilliseconds()));
        Assert.All(samples, sample => Assert.Equal(TelemetryValueStatus.NotDetected, sample.Status));
    }

    [Fact]
    public async Task SaveBatch_StatusTransitionsAreImmediateAndAvailableSamplesAreNeverThrottled()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        await using var store = new SqliteTelemetryStore(databasePath);
        await store.InitializeAsync();

        var metric = new TelemetryMetricDefinition(
            "sensor/transitions", "sensor/transitions", "Test", "Transition sensor", "unit");
        var start = DateTimeOffset.UtcNow;
        await store.SaveBatchAsync(new[]
        {
            new TelemetryWrite(metric, new TelemetrySample(start, null, TelemetryValueStatus.NotDetected)),
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(1), null, TelemetryValueStatus.UpdateFailed)),
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(2), null, TelemetryValueStatus.TemporarilyUnavailable)),
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(3), 10, TelemetryValueStatus.Available)),
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(4), 11, TelemetryValueStatus.Available)),
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(5), null, TelemetryValueStatus.NotDetected)),
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(6), null, TelemetryValueStatus.NotDetected))
        });

        var samples = await store.ReadSamplesAsync(metric.MetricId, start.AddSeconds(-1), start.AddSeconds(7));

        Assert.Equal(6, samples.Count);
        Assert.Equal(
            new[]
            {
                TelemetryValueStatus.NotDetected,
                TelemetryValueStatus.UpdateFailed,
                TelemetryValueStatus.TemporarilyUnavailable,
                TelemetryValueStatus.Available,
                TelemetryValueStatus.Available,
                TelemetryValueStatus.NotDetected
            },
            samples.Select(sample => sample.Status));
        Assert.Equal(10, samples[3].Value);
        Assert.Equal(11, samples[4].Value);
    }

    [Fact]
    public async Task SaveBatch_AfterReopen_RestoresLastUnavailableState()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        var metric = new TelemetryMetricDefinition(
            "sensor/restart", "sensor/restart", "Test", "Restart sensor", "unit");
        var start = DateTimeOffset.UtcNow;

        await using (var firstStore = new SqliteTelemetryStore(databasePath))
        {
            await firstStore.InitializeAsync();
            await firstStore.SaveBatchAsync(new[]
            {
                new TelemetryWrite(metric, new TelemetrySample(start, null, TelemetryValueStatus.NotDetected))
            });
        }

        await using var reopenedStore = new SqliteTelemetryStore(databasePath);
        await reopenedStore.InitializeAsync();
        await reopenedStore.SaveBatchAsync(new[]
        {
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(30), null, TelemetryValueStatus.NotDetected)),
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(60), null, TelemetryValueStatus.NotDetected))
        });

        var samples = await reopenedStore.ReadSamplesAsync(metric.MetricId, start.AddSeconds(-1), start.AddSeconds(61));

        Assert.Equal(2, samples.Count);
        Assert.Equal(start.ToUnixTimeMilliseconds(), samples[0].TimestampUtc.ToUnixTimeMilliseconds());
        Assert.Equal(start.AddSeconds(60).ToUnixTimeMilliseconds(), samples[1].TimestampUtc.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task SaveBatch_OutOfOrderSample_DoesNotRegressLatestStateInMemory()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        await using var store = new SqliteTelemetryStore(databasePath);
        await store.InitializeAsync();

        var metric = new TelemetryMetricDefinition(
            "sensor/out-of-order-memory", "sensor/out-of-order-memory", "Test", "Out of order sensor", "unit");
        var start = DateTimeOffset.UtcNow;

        await store.SaveBatchAsync(new[]
        {
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(120), null, TelemetryValueStatus.NotDetected)),
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(60), 42, TelemetryValueStatus.Available)),
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(150), null, TelemetryValueStatus.NotDetected)),
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(180), null, TelemetryValueStatus.NotDetected))
        });

        var samples = await store.ReadSamplesAsync(metric.MetricId, start, start.AddSeconds(181));

        Assert.Equal(3, samples.Count);
        Assert.Equal(
            new[]
            {
                start.AddSeconds(60).ToUnixTimeMilliseconds(),
                start.AddSeconds(120).ToUnixTimeMilliseconds(),
                start.AddSeconds(180).ToUnixTimeMilliseconds()
            },
            samples.Select(sample => sample.TimestampUtc.ToUnixTimeMilliseconds()));
    }

    [Fact]
    public async Task SaveBatch_AfterReopen_OutOfOrderSampleDoesNotRegressLatestState()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        var metric = new TelemetryMetricDefinition(
            "sensor/out-of-order-reopen", "sensor/out-of-order-reopen", "Test", "Out of order reopened sensor", "unit");
        var start = DateTimeOffset.UtcNow;

        await using (var firstStore = new SqliteTelemetryStore(databasePath))
        {
            await firstStore.InitializeAsync();
            await firstStore.SaveBatchAsync(new[]
            {
                new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(120), null, TelemetryValueStatus.NotDetected)),
                new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(60), 42, TelemetryValueStatus.Available))
            });
        }

        await using var reopenedStore = new SqliteTelemetryStore(databasePath);
        await reopenedStore.InitializeAsync();
        await reopenedStore.SaveBatchAsync(new[]
        {
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(150), null, TelemetryValueStatus.NotDetected)),
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(180), null, TelemetryValueStatus.NotDetected))
        });

        var samples = await reopenedStore.ReadSamplesAsync(metric.MetricId, start, start.AddSeconds(181));

        Assert.Equal(3, samples.Count);
        Assert.Equal(
            new[]
            {
                start.AddSeconds(60).ToUnixTimeMilliseconds(),
                start.AddSeconds(120).ToUnixTimeMilliseconds(),
                start.AddSeconds(180).ToUnixTimeMilliseconds()
            },
            samples.Select(sample => sample.TimestampUtc.ToUnixTimeMilliseconds()));
    }

    [Fact]
    public async Task SaveBatch_RolledBackTransaction_DoesNotAdvanceUnavailableHeartbeat()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        await using var store = new SqliteTelemetryStore(databasePath);
        await store.InitializeAsync();

        var start = DateTimeOffset.UtcNow;
        var metric = new TelemetryMetricDefinition(
            "sensor/rollback", "sensor/rollback", "Test", "Rollback sensor", "unit");
        var conflictingMetric = new TelemetryMetricDefinition(
            "sensor/conflict", "occupied-key", "Test", "Conflicting sensor", "unit");
        var existingMetric = new TelemetryMetricDefinition(
            "sensor/existing", "occupied-key", "Test", "Existing sensor", "unit");

        await store.SaveBatchAsync(new[]
        {
            new TelemetryWrite(metric, new TelemetrySample(start, null, TelemetryValueStatus.NotDetected)),
            new TelemetryWrite(existingMetric, new TelemetrySample(start, 1, TelemetryValueStatus.Available))
        });

        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => store.SaveBatchAsync(new[]
        {
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(60), null, TelemetryValueStatus.NotDetected)),
            new TelemetryWrite(conflictingMetric, new TelemetrySample(start.AddSeconds(60), 2, TelemetryValueStatus.Available))
        }));

        await store.SaveBatchAsync(new[]
        {
            new TelemetryWrite(metric, new TelemetrySample(start.AddSeconds(60), null, TelemetryValueStatus.NotDetected))
        });

        var samples = await store.ReadSamplesAsync(metric.MetricId, start.AddSeconds(-1), start.AddSeconds(61));

        Assert.Equal(2, samples.Count);
        Assert.Equal(start.AddSeconds(60).ToUnixTimeMilliseconds(), samples[1].TimestampUtc.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task SaveBatch_UnavailableDeduplication_DoesNotChangeDatabaseSchemaVersion()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        await using var store = new SqliteTelemetryStore(databasePath);
        await store.InitializeAsync();

        var metric = new TelemetryMetricDefinition(
            "sensor/schema", "sensor/schema", "Test", "Schema sensor", "unit");
        await store.SaveBatchAsync(new[]
        {
            new TelemetryWrite(metric, new TelemetrySample(DateTimeOffset.UtcNow, null, TelemetryValueStatus.Unsupported))
        });

        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = databasePath }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        Assert.Equal(2L, (long)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task DeleteSamplesBefore_RemovesOnlyOlderSamples()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        await using var store = new SqliteTelemetryStore(databasePath);
        await store.InitializeAsync();

        var metric = new TelemetryMetricDefinition(
            "system/ram/used", "system/ram/used", "Memory", "RAM used", "GB");
        var oldTime = DateTimeOffset.UtcNow.AddHours(-2);
        var recentTime = DateTimeOffset.UtcNow;
        await store.SaveBatchAsync(new[]
        {
            new TelemetryWrite(metric, new TelemetrySample(oldTime, 4, TelemetryValueStatus.Available)),
            new TelemetryWrite(metric, new TelemetrySample(recentTime, 5, TelemetryValueStatus.Available))
        });

        int deleted = await store.DeleteSamplesBeforeAsync(DateTimeOffset.UtcNow.AddHours(-1));
        var remaining = await store.ReadSamplesAsync(metric.MetricId, oldTime.AddMinutes(-1), recentTime.AddMinutes(1));

        Assert.Equal(1, deleted);
        Assert.Single(remaining);
        Assert.Equal(5, remaining[0].Value);
    }

    [Fact]
    public async Task DeleteSamplesBefore_RemovesLatestStateForFullyExpiredMetric()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        await using var store = new SqliteTelemetryStore(databasePath);
        await store.InitializeAsync();

        var metric = new TelemetryMetricDefinition(
            "hardware/retired/sensor", "hardware/retired/sensor", "Storage", "Retired sensor", "°C");
        DateTimeOffset oldTime = DateTimeOffset.UtcNow.AddHours(-25);
        await store.SaveBatchAsync(new[]
        {
            new TelemetryWrite(metric, new TelemetrySample(oldTime, null, TelemetryValueStatus.NotDetected))
        });

        int deleted = await store.DeleteSamplesBeforeAsync(DateTimeOffset.UtcNow.AddHours(-24));
        DateTimeOffset nextTime = oldTime.AddMilliseconds(1);
        await store.SaveBatchAsync(new[]
        {
            new TelemetryWrite(metric, new TelemetrySample(nextTime, null, TelemetryValueStatus.NotDetected))
        });

        var remaining = await store.ReadSamplesAsync(metric.MetricId, oldTime, nextTime.AddMilliseconds(1));

        Assert.Equal(1, deleted);
        var retained = Assert.Single(remaining);
        Assert.Equal(nextTime.ToUnixTimeMilliseconds(), retained.TimestampUtc.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task DeleteSamplesBefore_PreservesSampleExactlyAtCutoff()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        await using var store = new SqliteTelemetryStore(databasePath);
        await store.InitializeAsync();

        var metric = new TelemetryMetricDefinition(
            "system/disk/used_gb", "system/disk/used_gb", "disk", "Disk used", "GB");
        var cutoff = DateTimeOffset.UtcNow.AddHours(-24).ToUnixTimeMilliseconds();
        var boundaryTime = DateTimeOffset.FromUnixTimeMilliseconds(cutoff);
        var olderTime = boundaryTime.AddMilliseconds(-1);
        await store.SaveBatchAsync(new[]
        {
            new TelemetryWrite(metric, new TelemetrySample(olderTime, 10, TelemetryValueStatus.Available)),
            new TelemetryWrite(metric, new TelemetrySample(boundaryTime, 11, TelemetryValueStatus.Available))
        });

        int deleted = await store.DeleteSamplesBeforeAsync(boundaryTime);
        var remaining = await store.ReadSamplesAsync(metric.MetricId, olderTime, boundaryTime);

        Assert.Equal(1, deleted);
        var retained = Assert.Single(remaining);
        Assert.Equal(11, retained.Value);
        Assert.Equal(cutoff, retained.TimestampUtc.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task SaveBatch_InvalidNullStatus_IsRejectedWithoutPartialWrite()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        await using var store = new SqliteTelemetryStore(databasePath);
        await store.InitializeAsync();

        var metric = new TelemetryMetricDefinition(
            "cpu/load", "cpu/load", "CPU", "CPU Load", "%");
        var batch = new[]
        {
            new TelemetryWrite(metric, new TelemetrySample(DateTimeOffset.UtcNow, 20, TelemetryValueStatus.Available)),
            new TelemetryWrite(metric, new TelemetrySample(DateTimeOffset.UtcNow, null, TelemetryValueStatus.Available))
        };

        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveBatchAsync(batch));
        var samples = await store.ReadSamplesAsync(metric.MetricId, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Empty(samples);
    }

    [Fact]
    public async Task SaveBatch_DatabaseConstraintFailure_RollsBackEntireBatch()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        await using var store = new SqliteTelemetryStore(databasePath);
        await store.InitializeAsync();

        var timestamp = DateTimeOffset.UtcNow;
        var firstMetric = new TelemetryMetricDefinition(
            "test/first", "shared-key", "Test", "First metric", "unit");
        var conflictingMetric = new TelemetryMetricDefinition(
            "test/second", "shared-key", "Test", "Second metric", "unit");
        var batch = new[]
        {
            new TelemetryWrite(firstMetric,
                new TelemetrySample(timestamp, 1, TelemetryValueStatus.Available)),
            new TelemetryWrite(conflictingMetric,
                new TelemetrySample(timestamp, 2, TelemetryValueStatus.Available))
        };

        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(
            () => store.SaveBatchAsync(batch));

        var definitions = await store.ReadMetricDefinitionsAsync();
        Assert.Empty(definitions);
        var samples = await store.ReadSamplesAsync(
            firstMetric.MetricId, timestamp.AddMinutes(-1), timestamp.AddMinutes(1));
        Assert.Empty(samples);
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "PCMonitorLite.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}

public sealed class TelemetryWriterTests
{
    [Fact]
    public async Task DisposeAsync_DrainsAcceptedBatches()
    {
        var store = new BlockingTelemetryStore();
        var writer = new TelemetryWriter(store, queueCapacity: 2);
        Assert.True(writer.TryEnqueueBatch(CreateBatch("first")));
        await store.FirstWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(writer.TryEnqueueBatch(CreateBatch("second")));

        Task dispose = writer.DisposeAsync().AsTask();
        store.ReleaseFirstWrite.TrySetResult();
        await dispose;

        Assert.Equal(2, store.SavedBatchCount);
        Assert.Equal(0, writer.DroppedSampleCount);
        await store.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_ConcurrentCallsShareDrainTask()
    {
        var store = new BlockingTelemetryStore();
        var writer = new TelemetryWriter(store, queueCapacity: 2);
        Assert.True(writer.TryEnqueueBatch(CreateBatch("concurrent-dispose")));
        await store.FirstWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task firstDispose = writer.DisposeAsync().AsTask();
        Task secondDispose = writer.DisposeAsync().AsTask();
        Assert.Same(firstDispose, secondDispose);

        store.ReleaseFirstWrite.TrySetResult();
        await Task.WhenAll(firstDispose, secondDispose);

        Assert.Equal(1, store.SavedBatchCount);
        Assert.Equal(0, writer.DroppedSampleCount);
        await store.DisposeAsync();
    }

    [Fact]
    public async Task TryEnqueueBatch_WhenQueueIsFull_RejectsAndCountsWholeBatch()
    {
        var store = new BlockingTelemetryStore();
        var writer = new TelemetryWriter(store, queueCapacity: 1);
        Assert.True(writer.TryEnqueueBatch(CreateBatch("first")));
        await store.FirstWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(writer.TryEnqueueBatch(CreateBatch("second")));
        Assert.False(writer.TryEnqueueBatch(CreateBatch("third", count: 2)));
        Assert.Equal(2, writer.DroppedSampleCount);

        store.ReleaseFirstWrite.TrySetResult();
        await writer.DisposeAsync();
        Assert.Equal(2, store.SavedBatchCount);
        await store.DisposeAsync();
    }

    [Fact]
    public async Task Writer_CountsSamplesAfterPermanentStoreFailure()
    {
        var store = new PermanentFailureTelemetryStore();
        var writer = new TelemetryWriter(store, queueCapacity: 2, maxAttempts: 2);
        Assert.True(writer.TryEnqueueBatch(CreateBatch("permanent-failure", count: 3)));

        await writer.DisposeAsync();

        Assert.Equal(2, store.AttemptCount);
        Assert.Equal(3, writer.FailedSampleCount);
        Assert.Contains("failed after 2 attempts", writer.LastError);
        await store.DisposeAsync();
    }

    [Fact]
    public async Task Writer_RetriesTransientStoreFailures()
    {
        var store = new RetryTelemetryStore(failuresBeforeSuccess: 2);
        var writer = new TelemetryWriter(store, queueCapacity: 2, maxAttempts: 3);
        Assert.True(writer.TryEnqueueBatch(CreateBatch("retry")));
        await writer.DisposeAsync();

        Assert.Equal(3, store.AttemptCount);
        Assert.Equal(0, writer.FailedSampleCount);
        await store.DisposeAsync();
    }

    private static IReadOnlyCollection<TelemetryWrite> CreateBatch(string id, int count = 1)
    {
        return Enumerable.Range(0, count).Select(index =>
        {
            string metricId = $"{id}/{index}";
            return new TelemetryWrite(
                new TelemetryMetricDefinition(metricId, metricId, "Test", metricId, "unit"),
                new TelemetrySample(DateTimeOffset.UtcNow, index + 1, TelemetryValueStatus.Available));
        }).ToArray();
    }

    private sealed class BlockingTelemetryStore : ITelemetryStore
    {
        private int _savedBatchCount;
        public TaskCompletionSource FirstWriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SavedBatchCount => Volatile.Read(ref _savedBatchCount);

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async Task SaveBatchAsync(IReadOnlyCollection<TelemetryWrite> batch, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _savedBatchCount) == 1)
            {
                FirstWriteStarted.TrySetResult();
                await ReleaseFirstWrite.Task.WaitAsync(cancellationToken);
            }
        }

        public Task<IReadOnlyList<TelemetryMetricDefinition>> ReadMetricDefinitionsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TelemetryMetricDefinition>>(Array.Empty<TelemetryMetricDefinition>());

        public Task<IReadOnlyList<TelemetrySample>> ReadSamplesAsync(string metricId, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TelemetrySample>>(Array.Empty<TelemetrySample>());

        public Task<int> DeleteSamplesBeforeAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class PermanentFailureTelemetryStore : ITelemetryStore
    {
        private int _attemptCount;
        public int AttemptCount => Volatile.Read(ref _attemptCount);

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SaveBatchAsync(IReadOnlyCollection<TelemetryWrite> batch, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _attemptCount);
            throw new IOException("Simulated permanent storage failure.");
        }

        public Task<IReadOnlyList<TelemetryMetricDefinition>> ReadMetricDefinitionsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TelemetryMetricDefinition>>(Array.Empty<TelemetryMetricDefinition>());

        public Task<IReadOnlyList<TelemetrySample>> ReadSamplesAsync(string metricId, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TelemetrySample>>(Array.Empty<TelemetrySample>());

        public Task<int> DeleteSamplesBeforeAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RetryTelemetryStore(int failuresBeforeSuccess) : ITelemetryStore
    {
        private int _attemptCount;
        public int AttemptCount => Volatile.Read(ref _attemptCount);

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SaveBatchAsync(IReadOnlyCollection<TelemetryWrite> batch, CancellationToken cancellationToken = default)
        {
            int attempt = Interlocked.Increment(ref _attemptCount);
            if (attempt <= failuresBeforeSuccess)
                throw new IOException("Simulated transient storage failure.");
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<TelemetryMetricDefinition>> ReadMetricDefinitionsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TelemetryMetricDefinition>>(Array.Empty<TelemetryMetricDefinition>());

        public Task<IReadOnlyList<TelemetrySample>> ReadSamplesAsync(string metricId, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TelemetrySample>>(Array.Empty<TelemetrySample>());

        public Task<int> DeleteSamplesBeforeAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}