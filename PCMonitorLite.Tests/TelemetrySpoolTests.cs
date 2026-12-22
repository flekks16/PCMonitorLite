using PCMonitorLite.Telemetry;
using System.Text.Json;
using Xunit;

namespace PCMonitorLite.Tests;

public sealed class TelemetrySpoolTests
{
    [Fact]
    public async Task Spool_RecoveryKeepsOldestBatchesWhenConfiguredLimitIsExceeded()
    {
        string directory = CreateTempDirectory();
        string olderPath = Path.Combine(directory, "00000000000000000001.pending");
        string newerPath = Path.Combine(directory, "00000000000000000002.pending");

        // Create files in reverse order to ensure recovery does not depend on filesystem enumeration order.
        await File.WriteAllTextAsync(newerPath, JsonSerializer.Serialize(CreateBatch("newer")));
        await File.WriteAllTextAsync(olderPath, JsonSerializer.Serialize(CreateBatch("older")));

        var spool = new TelemetrySpool(directory, maxPendingBytes: 1024 * 1024, maxPendingBatches: 1);

        Assert.Equal(1, spool.PendingBatchCount);
        Assert.Equal(1, spool.QuarantinedBatchCount);

        var pending = await spool.ReadNextAsync();
        Assert.NotNull(pending);
        Assert.Equal("older", pending!.Writes[0].Metric.MetricId);
        spool.Remove(pending);

        Assert.Equal(0, spool.PendingBatchCount);
        Assert.Single(Directory.GetFiles(spool.QuarantineDirectory, "*.corrupt"));
    }

    [Fact]
    public async Task Spool_ReopensAndReplaysPendingBatchesInSequenceOrder()
    {
        string directory = CreateTempDirectory();
        var first = CreateBatch("first");
        var second = CreateBatch("second");

        var initial = new TelemetrySpool(directory);
        Assert.True(initial.TryEnqueue(first, out var firstError), firstError);
        Assert.True(initial.TryEnqueue(second, out var secondError), secondError);
        Assert.Equal(2, initial.PendingBatchCount);

        var reopened = new TelemetrySpool(directory);
        Assert.Equal(2, reopened.PendingBatchCount);

        var firstPending = await reopened.ReadNextAsync();
        Assert.NotNull(firstPending);
        Assert.Equal("first", firstPending!.Writes[0].Metric.MetricId);
        Assert.Equal(first.Single().EventId, firstPending.Writes[0].EventId);

        reopened.Remove(firstPending);
        var secondPending = await reopened.ReadNextAsync();
        Assert.NotNull(secondPending);
        Assert.Equal("second", secondPending!.Writes[0].Metric.MetricId);
        reopened.Remove(secondPending);

        Assert.Equal(0, reopened.PendingBatchCount);
        Assert.Equal(0, reopened.PendingBytes);
    }


    [Fact]
    public async Task Spool_QuarantinesCorruptOldestBatchAndContinuesReplay()
    {
        string directory = CreateTempDirectory();
        string corruptPath = Path.Combine(directory, "00000000000000000001.pending");
        string invalidNamePath = Path.Combine(directory, "not-a-sequence.pending");
        await File.WriteAllTextAsync(corruptPath, "{ this is not valid JSON");
        await File.WriteAllTextAsync(invalidNamePath, "orphaned");

        var spool = new TelemetrySpool(directory);
        Assert.Equal(1, spool.QuarantinedBatchCount);
        Assert.True(spool.TryEnqueue(CreateBatch("valid-after-corrupt"), out var enqueueError), enqueueError);
        Assert.Equal(2, spool.PendingBatchCount);

        var corrupt = await Assert.ThrowsAsync<TelemetrySpoolCorruptBatchException>(
            () => spool.ReadNextAsync());

        Assert.Equal(1, corrupt.Sequence);
        Assert.Equal(2, spool.QuarantinedBatchCount);
        Assert.Equal(1, spool.PendingBatchCount);
        Assert.Equal(2, Directory.GetFiles(spool.QuarantineDirectory, "*.corrupt").Length);

        var valid = await spool.ReadNextAsync();
        Assert.NotNull(valid);
        Assert.Equal("valid-after-corrupt", valid!.Writes[0].Metric.MetricId);
        spool.Remove(valid);

        var reopened = new TelemetrySpool(directory);
        Assert.Equal(2, reopened.QuarantinedBatchCount);
        Assert.Equal(0, reopened.PendingBatchCount);
    }

    [Fact]
    public async Task Spool_ContinuesPastCorruptBatchWhenQuarantineIsUnavailable()
    {
        string directory = CreateTempDirectory();
        await File.WriteAllTextAsync(
            Path.Combine(directory, "00000000000000000001.pending"),
            "{ invalid JSON");
        var spool = new TelemetrySpool(directory);
        Assert.True(spool.TryEnqueue(CreateBatch("later-valid"), out var secondError), secondError);

        string quarantineDirectory = spool.QuarantineDirectory;
        Directory.Delete(quarantineDirectory);
        await File.WriteAllTextAsync(quarantineDirectory, "blocks quarantine directory");

        var quarantineError = await Assert.ThrowsAsync<TelemetrySpoolQuarantineException>(
            () => spool.ReadNextAsync());
        Assert.Equal(1, quarantineError.Sequence);
        Assert.Equal(2, spool.PendingBatchCount);
        Assert.Equal(0, spool.QuarantinedBatchCount);

        var later = await spool.ReadNextAsync();
        Assert.NotNull(later);
        Assert.Equal("later-valid", later!.Writes[0].Metric.MetricId);
        spool.Remove(later);

        File.Delete(quarantineDirectory);
        Directory.CreateDirectory(quarantineDirectory);

        Assert.Null(await spool.ReadNextAsync());
        Assert.Equal(0, spool.PendingBatchCount);
        Assert.Equal(1, spool.QuarantinedBatchCount);
        Assert.Single(Directory.GetFiles(quarantineDirectory, "*.corrupt"));
    }

    [Fact]
    public async Task Spool_QuarantinesEmptyOrIncompleteBatch()
    {
        string directory = CreateTempDirectory();
        await File.WriteAllTextAsync(
            Path.Combine(directory, "00000000000000000001.pending"),
            "[null]");

        var spool = new TelemetrySpool(directory);
        await Assert.ThrowsAsync<TelemetrySpoolCorruptBatchException>(
            () => spool.ReadNextAsync());

        Assert.Equal(1, spool.QuarantinedBatchCount);
        Assert.Equal(0, spool.PendingBatchCount);
    }


    [Fact]
    public async Task Spool_QuarantinesStructurallyValidButInvalidTelemetry()
    {
        string directory = CreateTempDirectory();
        var invalidWrite = new TelemetryWrite(
            new TelemetryMetricDefinition("metric", "metric", "Test", "Metric", "unit"),
            new TelemetrySample(DateTimeOffset.UtcNow, 12.5, TelemetryValueStatus.NotDetected),
            Guid.NewGuid());
        await File.WriteAllTextAsync(
            Path.Combine(directory, "00000000000000000001.pending"),
            JsonSerializer.Serialize(new[] { invalidWrite }));

        var spool = new TelemetrySpool(directory);
        await Assert.ThrowsAsync<TelemetrySpoolCorruptBatchException>(
            () => spool.ReadNextAsync());

        Assert.Equal(1, spool.QuarantinedBatchCount);
        Assert.Equal(0, spool.PendingBatchCount);
    }

    [Fact]
    public void Spool_RejectsWritesWithoutStableEventIds()
    {
        string directory = CreateTempDirectory();
        var spool = new TelemetrySpool(directory);
        var write = new TelemetryWrite(
            new TelemetryMetricDefinition("metric", "metric", "Test", "Metric", "unit"),
            new TelemetrySample(DateTimeOffset.UtcNow, 12.5, TelemetryValueStatus.Available));

        Assert.False(spool.TryEnqueue(new[] { write }, out var error));
        Assert.Contains("invalid metric or sample", error ?? string.Empty);
        Assert.Equal(0, spool.PendingBatchCount);
        Assert.Empty(Directory.GetFiles(directory, "*.pending"));
    }

    [Fact]
    public void Spool_RejectsInvalidTelemetryBeforeWritingItToDisk()
    {
        string directory = CreateTempDirectory();
        var spool = new TelemetrySpool(directory);
        var invalidWrite = new TelemetryWrite(
            new TelemetryMetricDefinition("metric", "metric", "Test", "Metric", "unit"),
            new TelemetrySample(DateTimeOffset.UtcNow, 12.5, TelemetryValueStatus.NotDetected));

        Assert.False(spool.TryEnqueue(new[] { invalidWrite }, out var error));
        Assert.Contains("invalid metric or sample", error ?? string.Empty);
        Assert.Equal(0, spool.PendingBatchCount);
        Assert.Empty(Directory.GetFiles(directory, "*.pending"));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));

        // Rejected input must not consume the next durable sequence number.
        Assert.True(spool.TryEnqueue(CreateBatch("valid-after-rejection"), out var validError), validError);
        string[] pendingFiles = Directory.GetFiles(directory, "*.pending");
        Assert.Single(pendingFiles);
        Assert.Equal("00000000000000000001.pending", Path.GetFileName(pendingFiles[0]));
    }

    [Fact]
    public async Task Spool_ReplaysMaximumSequenceFileAndResetsAfterRemoval()
    {
        string directory = CreateTempDirectory();
        var initial = new TelemetrySpool(directory);
        Assert.True(initial.TryEnqueue(CreateBatch("maximum-sequence"), out var initialError), initialError);

        string firstPath = Path.Combine(
            directory,
            "00000000000000000001.pending");
        string maximumPath = Path.Combine(
            directory,
            long.MaxValue.ToString("D20", System.Globalization.CultureInfo.InvariantCulture) + ".pending");
        File.Move(firstPath, maximumPath);

        var spool = new TelemetrySpool(directory);
        Assert.Equal(1, spool.PendingBatchCount);
        Assert.False(spool.TryEnqueue(CreateBatch("blocked-until-replay"), out var exhaustedError));
        Assert.Contains("sequence space is exhausted", exhaustedError ?? string.Empty);

        var pending = await spool.ReadNextAsync();
        Assert.NotNull(pending);
        Assert.Equal("maximum-sequence", pending!.Writes[0].Metric.MetricId);
        spool.Remove(pending);

        Assert.Equal(0, spool.PendingBatchCount);
        Assert.True(spool.TryEnqueue(CreateBatch("after-replay"), out var retryError), retryError);
        Assert.Equal(1, spool.PendingBatchCount);
    }

    [Fact]
    public void Spool_RejectsSequenceOverflowWithoutCreatingAnotherFile()
    {
        string directory = CreateTempDirectory();
        string lastSequencePath = Path.Combine(
            directory,
            (long.MaxValue - 1).ToString("D20", System.Globalization.CultureInfo.InvariantCulture) + ".pending");
        File.WriteAllText(lastSequencePath, "existing durable batch");
        var spool = new TelemetrySpool(directory);

        Assert.False(spool.TryEnqueue(CreateBatch("overflow"), out var error));
        Assert.Contains("sequence space is exhausted", error ?? string.Empty);
        Assert.Equal(1, spool.PendingBatchCount);
        Assert.Equal(new[] { lastSequencePath }, Directory.GetFiles(directory, "*.pending"));
    }

    [Fact]
    public void Spool_RecoveryEnforcesConfiguredPendingBatchLimit()
    {
        string directory = CreateTempDirectory();
        string firstPath = Path.Combine(directory, "00000000000000000001.pending");
        string secondPath = Path.Combine(directory, "00000000000000000002.pending");
        File.WriteAllText(firstPath, JsonSerializer.Serialize(CreateBatch("recovered-first")));
        File.WriteAllText(secondPath, JsonSerializer.Serialize(CreateBatch("recovered-second")));

        var spool = new TelemetrySpool(directory, maxPendingBytes: 1024 * 1024, maxPendingBatches: 1);

        Assert.Equal(1, spool.PendingBatchCount);
        Assert.InRange(spool.PendingBytes, 1, 1024 * 1024);
        Assert.Equal(1, spool.QuarantinedBatchCount);
        Assert.Equal(1, Directory.GetFiles(spool.QuarantineDirectory, "*.corrupt").Length);
        Assert.Equal(0, spool.StartupRecoveryFailureCount);
    }

    [Fact]
    public void Spool_RecoveryQuarantinesPendingFileExceedingByteLimit()
    {
        string directory = CreateTempDirectory();
        string pendingPath = Path.Combine(directory, "00000000000000000001.pending");
        File.WriteAllText(pendingPath, JsonSerializer.Serialize(CreateBatch("oversized-recovered-batch")));

        var spool = new TelemetrySpool(directory, maxPendingBytes: 32, maxPendingBatches: 10);

        Assert.Equal(0, spool.PendingBatchCount);
        Assert.Equal(0, spool.PendingBytes);
        Assert.Equal(1, spool.QuarantinedBatchCount);
        Assert.Single(Directory.GetFiles(spool.QuarantineDirectory, "*.corrupt"));
        Assert.Equal(0, spool.StartupRecoveryFailureCount);
    }

    [Fact]
    public void Spool_EnforcesBatchLimitWithoutReplacingExistingData()
    {
        string directory = CreateTempDirectory();
        var spool = new TelemetrySpool(directory, maxPendingBytes: 1024 * 1024, maxPendingBatches: 1);

        Assert.True(spool.TryEnqueue(CreateBatch("kept"), out var firstError), firstError);
        Assert.False(spool.TryEnqueue(CreateBatch("rejected"), out var secondError));
        Assert.NotNull(secondError);
        Assert.Equal(1, spool.PendingBatchCount);
    }


    [Fact]
    public async Task Writer_QuarantinesCorruptBatchAndReplaysFollowingBatches()
    {
        string directory = CreateTempDirectory();
        await File.WriteAllTextAsync(
            Path.Combine(directory, "00000000000000000001.pending"),
            "{ invalid JSON");

        var spool = new TelemetrySpool(directory);
        Assert.True(spool.TryEnqueue(CreateBatch("valid-pending"), out var spoolError), spoolError);

        var store = new SwitchableTelemetryStore();
        var writer = new TelemetryWriter(
            store,
            queueCapacity: 4,
            maxAttempts: 1,
            spool: spool,
            recoveryRetryInterval: TimeSpan.FromMilliseconds(10));

        Assert.True(writer.TryEnqueueBatch(CreateBatch("new-live-batch")));
        await WaitUntilAsync(() => store.SavedMetricIds.Count == 2);
        await writer.DisposeAsync();

        Assert.Equal(new[] { "valid-pending", "new-live-batch" }, store.SavedMetricIds);
        Assert.Equal(1, writer.SpoolQuarantinedBatchCount);
        Assert.Equal(0, spool.PendingBatchCount);
        Assert.Equal(1, spool.QuarantinedBatchCount);
        await store.DisposeAsync();
    }

    [Fact]
    public async Task Writer_ContinuesReplayWhenQuarantineIsUnavailableAndRecoversLater()
    {
        string directory = CreateTempDirectory();
        await File.WriteAllTextAsync(
            Path.Combine(directory, "00000000000000000001.pending"),
            "{ invalid JSON");
        var spool = new TelemetrySpool(directory);
        Assert.True(spool.TryEnqueue(CreateBatch("later-valid"), out var secondError), secondError);

        string quarantineDirectory = spool.QuarantineDirectory;
        Directory.Delete(quarantineDirectory);
        await File.WriteAllTextAsync(quarantineDirectory, "blocks quarantine directory");

        var store = new SwitchableTelemetryStore();
        var writer = new TelemetryWriter(
            store,
            queueCapacity: 4,
            maxAttempts: 1,
            spool: spool,
            recoveryRetryInterval: TimeSpan.FromMilliseconds(10),
            maxReplayBatchesPerCycle: 2);

        Assert.True(writer.TryEnqueueBatch(CreateBatch("new-live-batch")));
        await WaitUntilAsync(() => store.SavedMetricIds.Contains("later-valid"));
        await WaitUntilAsync(() => spool.PendingBatchCount == 2);
        Assert.Contains("could not be quarantined", writer.LastError ?? string.Empty);

        File.Delete(quarantineDirectory);
        Directory.CreateDirectory(quarantineDirectory);

        Assert.True(writer.TryEnqueueBatch(CreateBatch("after-quarantine-recovery")));
        await WaitUntilAsync(() => store.SavedMetricIds.Count == 3 && spool.PendingBatchCount == 0);
        await writer.DisposeAsync();

        Assert.Equal(
            new[] { "later-valid", "new-live-batch", "after-quarantine-recovery" },
            store.SavedMetricIds);
        Assert.Equal(1, writer.SpoolQuarantinedBatchCount);
        Assert.Equal(0, writer.FailedSampleCount);
        await store.DisposeAsync();
    }

    [Fact]
    public async Task Writer_AssignsStableEventIdBeforeSpoolingBatch()
    {
        string directory = CreateTempDirectory();
        var spool = new TelemetrySpool(directory);
        var store = new SwitchableTelemetryStore { FailWrites = true };
        var writer = new TelemetryWriter(
            store,
            queueCapacity: 2,
            maxAttempts: 1,
            spool: spool,
            recoveryRetryInterval: TimeSpan.FromMilliseconds(10));
        var write = new TelemetryWrite(
            new TelemetryMetricDefinition("writer/event-id", "writer/event-id", "Test", "Event ID", "unit"),
            new TelemetrySample(DateTimeOffset.UtcNow, 1, TelemetryValueStatus.Available));

        Assert.Equal(Guid.Empty, write.EventId);
        Assert.True(writer.TryEnqueueBatch(new[] { write }));
        await WaitUntilAsync(() => spool.PendingBatchCount == 1);

        var pending = await spool.ReadNextAsync();
        Assert.NotNull(pending);
        Assert.NotEqual(Guid.Empty, pending!.Writes[0].EventId);
        spool.Remove(pending);

        await writer.DisposeAsync();
        await store.DisposeAsync();
    }

    [Fact]
    public async Task Writer_ReplaysSpoolBeforeWritingNewBatchesAfterRecovery()
    {
        string directory = CreateTempDirectory();
        var spool = new TelemetrySpool(directory);
        var store = new SwitchableTelemetryStore { FailWrites = true };
        var writer = new TelemetryWriter(
            store,
            queueCapacity: 4,
            maxAttempts: 1,
            spool: spool,
            recoveryRetryInterval: TimeSpan.FromMilliseconds(10));

        Assert.True(writer.TryEnqueueBatch(CreateBatch("first")));
        await WaitUntilAsync(() => spool.PendingBatchCount == 1);

        store.FailWrites = false;
        await Task.Delay(30);
        Assert.True(writer.TryEnqueueBatch(CreateBatch("second")));
        await WaitUntilAsync(() => store.SavedMetricIds.Count == 2);
        await writer.DisposeAsync();

        Assert.Equal(new[] { "first", "second" }, store.SavedMetricIds);
        Assert.Equal(0, spool.PendingBatchCount);
        Assert.Equal(0, writer.FailedSampleCount);
        Assert.All(store.SavedEventIds, eventId => Assert.NotEqual(Guid.Empty, eventId));
        Assert.Null(writer.LastError);
        await store.DisposeAsync();
    }


    [Fact]
    public async Task Writer_RejectsSpoolAttachmentAfterShutdownBegins()
    {
        string directory = CreateTempDirectory();
        var store = new BlockingTelemetryStore();
        var writer = new TelemetryWriter(store, queueCapacity: 2, maxAttempts: 1);

        Assert.True(writer.TryEnqueueBatch(CreateBatch("shutdown-attachment")));
        await store.SaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Task<TelemetryWriterShutdownResult> shutdown = writer.ShutdownAsync(
            TimeSpan.Zero,
            TimeSpan.Zero);

        Assert.False(writer.TryAttachSpool(new TelemetrySpool(Path.Combine(directory, "late-spool"))));

        store.ReleaseSave.TrySetResult();
        await shutdown.WaitAsync(TimeSpan.FromSeconds(2));
        await writer.DisposeAsync();
        await store.DisposeAsync();
    }

    [Fact]
    public async Task Writer_AttachesSpoolAfterStartupAndUsesItForLaterFailures()
    {
        string directory = CreateTempDirectory();
        var store = new SwitchableTelemetryStore();
        var writer = new TelemetryWriter(
            store,
            queueCapacity: 4,
            maxAttempts: 1,
            recoveryRetryInterval: TimeSpan.FromMilliseconds(10));
        var spool = new TelemetrySpool(Path.Combine(directory, "spool"));

        // The writer is already running and has successfully written before a spool exists.
        Assert.True(writer.TryEnqueueBatch(CreateBatch("before-spool-attachment")));
        await WaitUntilAsync(() => store.SavedMetricIds.Count == 1);

        Assert.True(writer.TryAttachSpool(spool));
        Assert.False(writer.TryAttachSpool(new TelemetrySpool(Path.Combine(directory, "second-spool"))));

        // A later SQLite failure must now be durably preserved by the newly attached spool.
        store.FailWrites = true;
        Assert.True(writer.TryEnqueueBatch(CreateBatch("stored-after-attach")));
        await WaitUntilAsync(() => spool.PendingBatchCount == 1);

        store.FailWrites = false;
        await Task.Delay(30);
        Assert.True(writer.TryEnqueueBatch(CreateBatch("new-after-recovery")));
        await WaitUntilAsync(() => spool.PendingBatchCount == 0 && store.SavedMetricIds.Count == 3);

        await writer.DisposeAsync();

        Assert.Equal(
            new[] { "before-spool-attachment", "stored-after-attach", "new-after-recovery" },
            store.SavedMetricIds);
        Assert.Equal(0, writer.FailedSampleCount);
        await store.DisposeAsync();
    }

    [Fact]
    public async Task Writer_ReplayAfterCommitAcknowledgementFailure_DoesNotDuplicateSamples()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        await using var sqliteStore = new SqliteTelemetryStore(databasePath);
        await sqliteStore.InitializeAsync();

        var store = new CommitThenFailOnceStore(sqliteStore);
        var spool = new TelemetrySpool(Path.Combine(directory, "spool"));
        var writer = new TelemetryWriter(
            store,
            queueCapacity: 4,
            maxAttempts: 1,
            spool: spool,
            recoveryRetryInterval: TimeSpan.FromMilliseconds(10));

        Assert.True(writer.TryEnqueueBatch(CreateBatch("committed-before-error")));
        await WaitUntilAsync(() => spool.PendingBatchCount == 1);

        // The first SQLite transaction committed, but the caller received an error.
        // Replaying the same EventId must not create a duplicate row.
        store.FailAfterCommitOnce = false;
        Assert.True(writer.TryEnqueueBatch(CreateBatch("after-recovery")));
        await WaitUntilAsync(() => spool.PendingBatchCount == 0 && store.SuccessfulSaveCalls >= 3);

        await writer.DisposeAsync();

        var replayedSamples = await sqliteStore.ReadSamplesAsync(
            "committed-before-error",
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddMinutes(1));
        var newSamples = await sqliteStore.ReadSamplesAsync(
            "after-recovery",
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddMinutes(1));

        Assert.Single(replayedSamples);
        Assert.Single(newSamples);
        Assert.Equal(0, writer.FailedSampleCount);
        Assert.Equal(0, spool.PendingBatchCount);
    }

    [Fact]
    public async Task Writer_ReportsSampleLossWhenSpoolDirectoryBecomesUnavailable()
    {
        string directory = CreateTempDirectory();
        var spool = new TelemetrySpool(directory);
        Directory.Delete(directory, recursive: true);
        await File.WriteAllTextAsync(directory, "blocks spool directory");

        var store = new SwitchableTelemetryStore { FailWrites = true };
        var writer = new TelemetryWriter(
            store,
            queueCapacity: 2,
            maxAttempts: 1,
            spool: spool);

        Assert.True(writer.TryEnqueueBatch(CreateBatch("cannot-be-preserved")));
        await WaitUntilAsync(() => writer.FailedSampleCount == 1);

        Assert.Equal(1, writer.SpoolFailureCount);
        Assert.Contains("Could not persist telemetry spool batch", writer.LastError ?? string.Empty);
        Assert.Equal(0, writer.SpoolPendingBatchCount);

        await writer.DisposeAsync();
        await store.DisposeAsync();
    }

    [Fact]
    public async Task Shutdown_WhenStoreStalls_SpoolsInFlightAndQueuedBatches()
    {
        string directory = CreateTempDirectory();
        var spool = new TelemetrySpool(directory);
        var store = new BlockingTelemetryStore();
        var writer = new TelemetryWriter(
            store,
            queueCapacity: 4,
            maxAttempts: 1,
            spool: spool);

        Assert.True(writer.TryEnqueueBatch(CreateBatch("in-flight")));
        await store.SaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(writer.TryEnqueueBatch(CreateBatch("queued")));

        var result = await writer.ShutdownAsync(
            gracefulTimeout: TimeSpan.FromMilliseconds(50),
            emergencySpoolTimeout: TimeSpan.FromSeconds(2));

        Assert.False(result.GracefulDrainCompleted);
        Assert.True(result.EmergencySpoolCompleted);
        Assert.False(result.WorkerStopped);
        Assert.Equal(2, result.EmergencySpoolBatchCount);
        Assert.Equal(2, spool.PendingBatchCount);

        var first = await spool.ReadNextAsync();
        Assert.NotNull(first);
        Assert.Equal("in-flight", first!.Writes[0].Metric.MetricId);
        spool.Remove(first);

        var second = await spool.ReadNextAsync();
        Assert.NotNull(second);
        Assert.Equal("queued", second!.Writes[0].Metric.MetricId);
        spool.Remove(second);

        store.ReleaseSave.TrySetResult();
        await WaitUntilAsync(() => writer.IsWorkerStopped);
        await writer.DisposeAsync();
        await store.DisposeAsync();
    }


    [Fact]
    public async Task Shutdown_WhenSpoolCapacityIsInsufficient_ReportsUnpreservedSamples()
    {
        string directory = CreateTempDirectory();
        var spool = new TelemetrySpool(
            directory,
            maxPendingBytes: 1024 * 1024,
            maxPendingBatches: 1);
        var store = new BlockingTelemetryStore();
        var writer = new TelemetryWriter(
            store,
            queueCapacity: 4,
            maxAttempts: 1,
            spool: spool);

        Assert.True(writer.TryEnqueueBatch(CreateBatch("first")));
        await store.SaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(writer.TryEnqueueBatch(CreateBatch("second")));

        var result = await writer.ShutdownAsync(
            gracefulTimeout: TimeSpan.FromMilliseconds(50),
            emergencySpoolTimeout: TimeSpan.FromSeconds(2));

        Assert.False(result.GracefulDrainCompleted);
        Assert.False(result.EmergencySpoolCompleted);
        Assert.Equal(1, spool.PendingBatchCount);
        Assert.Equal(1, result.FailedSampleCount);
        Assert.Equal(1, writer.SpoolFailureCount);

        store.ReleaseSave.TrySetResult();
        await WaitUntilAsync(() => writer.IsWorkerStopped);
        await writer.DisposeAsync();
        await store.DisposeAsync();
    }

    private sealed class CommitThenFailOnceStore(SqliteTelemetryStore innerStore) : ITelemetryStore
    {
        private int _failAfterCommit = 1;
        private int _successfulSaveCalls;

        public bool FailAfterCommitOnce
        {
            get => Volatile.Read(ref _failAfterCommit) != 0;
            set => Volatile.Write(ref _failAfterCommit, value ? 1 : 0);
        }

        public int SuccessfulSaveCalls => Volatile.Read(ref _successfulSaveCalls);

        public Task InitializeAsync(CancellationToken cancellationToken = default)
            => innerStore.InitializeAsync(cancellationToken);

        public async Task SaveBatchAsync(
            IReadOnlyCollection<TelemetryWrite> batch,
            CancellationToken cancellationToken = default)
        {
            await innerStore.SaveBatchAsync(batch, cancellationToken);
            Interlocked.Increment(ref _successfulSaveCalls);
            if (Interlocked.Exchange(ref _failAfterCommit, 0) != 0)
                throw new IOException("Simulated acknowledgement loss after SQLite commit.");
        }

        public Task<IReadOnlyList<TelemetryMetricDefinition>> ReadMetricDefinitionsAsync(
            CancellationToken cancellationToken = default)
            => innerStore.ReadMetricDefinitionsAsync(cancellationToken);

        public Task<IReadOnlyList<TelemetrySample>> ReadSamplesAsync(
            string metricId,
            DateTimeOffset fromUtc,
            DateTimeOffset toUtc,
            CancellationToken cancellationToken = default)
            => innerStore.ReadSamplesAsync(metricId, fromUtc, toUtc, cancellationToken);

        public Task<int> DeleteSamplesBeforeAsync(
            DateTimeOffset cutoffUtc,
            CancellationToken cancellationToken = default)
            => innerStore.DeleteSamplesBeforeAsync(cutoffUtc, cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BlockingTelemetryStore : ITelemetryStore
    {
        public TaskCompletionSource SaveStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSave { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task InitializeAsync(CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public async Task SaveBatchAsync(
            IReadOnlyCollection<TelemetryWrite> batch,
            CancellationToken cancellationToken = default)
        {
            SaveStarted.TrySetResult();
            // Deliberately ignores cancellation to simulate a provider or disk call that stalls.
            await ReleaseSave.Task.ConfigureAwait(false);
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

    private static IReadOnlyCollection<TelemetryWrite> CreateBatch(string id)
    {
        return new[]
        {
            new TelemetryWrite(
                new TelemetryMetricDefinition(id, id, "Test", id, "unit"),
                new TelemetrySample(DateTimeOffset.UtcNow, 1, TelemetryValueStatus.Available),
                Guid.NewGuid())
        };
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "PCMonitorLite.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class SwitchableTelemetryStore : ITelemetryStore
    {
        private readonly List<string> _savedMetricIds = new();
        private readonly List<Guid> _savedEventIds = new();
        private readonly object _sync = new();

        private int _failWrites;
        public bool FailWrites
        {
            get => Volatile.Read(ref _failWrites) != 0;
            set => Volatile.Write(ref _failWrites, value ? 1 : 0);
        }
        public IReadOnlyList<string> SavedMetricIds
        {
            get { lock (_sync) return _savedMetricIds.ToArray(); }
        }
        public IReadOnlyList<Guid> SavedEventIds
        {
            get { lock (_sync) return _savedEventIds.ToArray(); }
        }

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SaveBatchAsync(IReadOnlyCollection<TelemetryWrite> batch, CancellationToken cancellationToken = default)
        {
            if (FailWrites)
                throw new IOException("Simulated temporary database outage.");

            lock (_sync)
            {
                _savedMetricIds.AddRange(batch.Select(item => item.Metric.MetricId));
                _savedEventIds.AddRange(batch.Select(item => item.EventId));
            }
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
