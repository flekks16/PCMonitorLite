using Microsoft.Data.Sqlite;
using PCMonitorLite.Telemetry;
using Xunit;

namespace PCMonitorLite.Tests;

public sealed class TelemetryIdempotencyTests
{
    [Fact]
    public async Task SaveBatch_ReplayedEventId_DoesNotCreateDuplicateSample()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        await using var store = new SqliteTelemetryStore(databasePath);
        await store.InitializeAsync();

        var metric = new TelemetryMetricDefinition(
            "test/idempotent", "test/idempotent", "Test", "Idempotent", "unit");
        var write = new TelemetryWrite(
            metric,
            new TelemetrySample(DateTimeOffset.UtcNow, 42, TelemetryValueStatus.Available),
            Guid.NewGuid());

        await store.SaveBatchAsync(new[] { write });
        await store.SaveBatchAsync(new[] { write });

        var samples = await store.ReadSamplesAsync(
            metric.MetricId, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));

        var sample = Assert.Single(samples);
        Assert.Equal(42, sample.Value);
    }

    [Fact]
    public async Task InitializeAsync_AfterTemporaryOpenFailure_CanRecoverOnSameStoreInstance()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        Directory.CreateDirectory(databasePath);

        await using var store = new SqliteTelemetryStore(databasePath);

        await Assert.ThrowsAsync<SqliteException>(() => store.InitializeAsync());

        Directory.Delete(databasePath);
        await store.InitializeAsync();

        var metric = new TelemetryMetricDefinition(
            "recovery/test", "recovery/test", "Test", "Recovery metric", "unit");
        await store.SaveBatchAsync(new[]
        {
            new TelemetryWrite(
                metric,
                new TelemetrySample(DateTimeOffset.UtcNow, 9, TelemetryValueStatus.Available),
                Guid.NewGuid())
        });

        var samples = await store.ReadSamplesAsync(
            metric.MetricId,
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddMinutes(1));

        Assert.Single(samples);
        Assert.Equal(9, samples[0].Value);
    }

    [Fact]
    public async Task InitializeAsync_MigratesVersionOneDatabaseWithoutLosingHistory()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "telemetry.db");
        var timestamp = DateTimeOffset.UtcNow.AddMinutes(-1);

        await using (var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE MetricDefinitions (
                    MetricId TEXT NOT NULL PRIMARY KEY,
                    MetricKey TEXT NOT NULL UNIQUE,
                    Component TEXT NOT NULL,
                    DisplayName TEXT NOT NULL,
                    Unit TEXT NOT NULL,
                    UpdatedUtcMs INTEGER NOT NULL
                );
                CREATE TABLE TelemetrySamples (
                    SampleId INTEGER PRIMARY KEY AUTOINCREMENT,
                    MetricId TEXT NOT NULL,
                    TimestampUtcMs INTEGER NOT NULL,
                    Value REAL NULL,
                    Status INTEGER NOT NULL,
                    FOREIGN KEY (MetricId) REFERENCES MetricDefinitions(MetricId)
                );
                CREATE INDEX IX_TelemetrySamples_Metric_Time
                    ON TelemetrySamples (MetricId, TimestampUtcMs);
                CREATE INDEX IX_TelemetrySamples_Time
                    ON TelemetrySamples (TimestampUtcMs);
                INSERT INTO MetricDefinitions
                    (MetricId, MetricKey, Component, DisplayName, Unit, UpdatedUtcMs)
                VALUES ('legacy/test', 'legacy/test', 'Test', 'Legacy metric', 'unit', 1);
                INSERT INTO TelemetrySamples
                    (MetricId, TimestampUtcMs, Value, Status)
                VALUES ('legacy/test', $timestamp, 7, 0);
                PRAGMA user_version = 1;
                """;
            command.Parameters.AddWithValue("$timestamp", timestamp.ToUnixTimeMilliseconds());
            await command.ExecuteNonQueryAsync();
        }

        await using var store = new SqliteTelemetryStore(databasePath);
        await store.InitializeAsync();

        var metric = new TelemetryMetricDefinition(
            "legacy/test", "legacy/test", "Test", "Legacy metric", "unit");
        await store.SaveBatchAsync(new[]
        {
            new TelemetryWrite(metric,
                new TelemetrySample(timestamp.AddSeconds(1), 8, TelemetryValueStatus.Available),
                Guid.NewGuid())
        });

        var samples = await store.ReadSamplesAsync(
            "legacy/test", timestamp.AddSeconds(-1), timestamp.AddSeconds(2));
        Assert.Equal(2, samples.Count);
        Assert.Equal(7, samples[0].Value);
        Assert.Equal(8, samples[1].Value);

        await using var verifyConnection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString());
        await verifyConnection.OpenAsync();
        await using var versionCommand = verifyConnection.CreateCommand();
        versionCommand.CommandText = "PRAGMA user_version;";
        Assert.Equal(2L, (long)(await versionCommand.ExecuteScalarAsync())!);
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "PCMonitorLite.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
