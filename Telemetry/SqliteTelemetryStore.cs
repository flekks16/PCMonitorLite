using System.IO;
using Microsoft.Data.Sqlite;

namespace PCMonitorLite.Telemetry;

/// <summary>
/// SQLite-backed telemetry store. Calls are serialized per instance and writes use transactions.
/// The caller is expected to invoke writes from a background worker, not the UI dispatcher.
/// </summary>
public sealed class SqliteTelemetryStore : ITelemetryStore
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private const long UnavailableHeartbeatIntervalMs = 60_000;
    private readonly Dictionary<string, LatestSampleState> _latestSampleStates = new(StringComparer.Ordinal);
    private bool _initialized;
    private bool _disposed;

    public SqliteTelemetryStore(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var fullPath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 5
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_initialized)
                return;

            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

            // WAL is a database-level setting; configure it once during initialization.
            await using (var journalCommand = connection.CreateCommand())
            {
                journalCommand.CommandText = "PRAGMA journal_mode = WAL;";
                await journalCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var versionCommand = connection.CreateCommand();
            versionCommand.CommandText = "PRAGMA user_version;";
            var versionResult = await versionCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            var schemaVersion = Convert.ToInt32(versionResult, System.Globalization.CultureInfo.InvariantCulture);

            if (schemaVersion > 2)
                throw new InvalidOperationException($"Database schema version {schemaVersion} is newer than this application supports.");

            if (schemaVersion == 0)
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await using var migrationCommand = connection.CreateCommand();
                migrationCommand.Transaction = (SqliteTransaction)transaction;
                migrationCommand.CommandText = """
                    CREATE TABLE IF NOT EXISTS MetricDefinitions (
                        MetricId TEXT NOT NULL PRIMARY KEY,
                        MetricKey TEXT NOT NULL UNIQUE,
                        Component TEXT NOT NULL,
                        DisplayName TEXT NOT NULL,
                        Unit TEXT NOT NULL,
                        UpdatedUtcMs INTEGER NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS TelemetrySamples (
                        SampleId INTEGER PRIMARY KEY AUTOINCREMENT,
                        MetricId TEXT NOT NULL,
                        TimestampUtcMs INTEGER NOT NULL,
                        Value REAL NULL,
                        Status INTEGER NOT NULL,
                        FOREIGN KEY (MetricId) REFERENCES MetricDefinitions(MetricId)
                    );

                    CREATE INDEX IF NOT EXISTS IX_TelemetrySamples_Metric_Time
                        ON TelemetrySamples (MetricId, TimestampUtcMs);

                    CREATE INDEX IF NOT EXISTS IX_TelemetrySamples_Time
                        ON TelemetrySamples (TimestampUtcMs);

                    ALTER TABLE TelemetrySamples ADD COLUMN EventId TEXT NULL;
                    CREATE UNIQUE INDEX IF NOT EXISTS IX_TelemetrySamples_EventId
                        ON TelemetrySamples (EventId);
                    PRAGMA user_version = 2;
                    """;
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (schemaVersion == 1)
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await using var migrationCommand = connection.CreateCommand();
                migrationCommand.Transaction = (SqliteTransaction)transaction;
                migrationCommand.CommandText = """
                    ALTER TABLE TelemetrySamples ADD COLUMN EventId TEXT NULL;
                    CREATE UNIQUE INDEX IF NOT EXISTS IX_TelemetrySamples_EventId
                        ON TelemetrySamples (EventId);
                    PRAGMA user_version = 2;
                    """;
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            ReplaceLatestSampleStates(
                await ReadLatestSampleStatesAsync(connection, cancellationToken).ConfigureAwait(false));
            _initialized = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveBatchAsync(
        IReadOnlyCollection<TelemetryWrite> batch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.Count == 0)
            return;

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction();

            await using var metricCommand = connection.CreateCommand();
            metricCommand.Transaction = transaction;
            metricCommand.CommandText = """
                INSERT INTO MetricDefinitions
                    (MetricId, MetricKey, Component, DisplayName, Unit, UpdatedUtcMs)
                VALUES
                    ($id, $key, $component, $name, $unit, $updated)
                ON CONFLICT(MetricId) DO UPDATE SET
                    MetricKey = excluded.MetricKey,
                    Component = excluded.Component,
                    DisplayName = excluded.DisplayName,
                    Unit = excluded.Unit,
                    UpdatedUtcMs = excluded.UpdatedUtcMs
                WHERE MetricDefinitions.MetricKey IS NOT excluded.MetricKey
                    OR MetricDefinitions.Component IS NOT excluded.Component
                    OR MetricDefinitions.DisplayName IS NOT excluded.DisplayName
                    OR MetricDefinitions.Unit IS NOT excluded.Unit;
                """;
            var id = metricCommand.Parameters.Add("$id", SqliteType.Text);
            var key = metricCommand.Parameters.Add("$key", SqliteType.Text);
            var component = metricCommand.Parameters.Add("$component", SqliteType.Text);
            var name = metricCommand.Parameters.Add("$name", SqliteType.Text);
            var unit = metricCommand.Parameters.Add("$unit", SqliteType.Text);
            var updated = metricCommand.Parameters.Add("$updated", SqliteType.Integer);

            await using var sampleCommand = connection.CreateCommand();
            sampleCommand.Transaction = transaction;
            sampleCommand.CommandText = """
                INSERT INTO TelemetrySamples (MetricId, TimestampUtcMs, Value, Status, EventId)
                VALUES ($id, $timestamp, $value, $status, $eventId)
                ON CONFLICT(EventId) DO NOTHING;
                """;
            var sampleId = sampleCommand.Parameters.Add("$id", SqliteType.Text);
            var timestamp = sampleCommand.Parameters.Add("$timestamp", SqliteType.Integer);
            var value = sampleCommand.Parameters.Add("$value", SqliteType.Real);
            var status = sampleCommand.Parameters.Add("$status", SqliteType.Integer);
            var eventId = sampleCommand.Parameters.Add("$eventId", SqliteType.Text);

            // Stage state changes locally. The in-memory cache is updated only after
            // the transaction commits, so a failed batch can never suppress a retry.
            var pendingStates = new Dictionary<string, LatestSampleState>(StringComparer.Ordinal);

            foreach (var item in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Validate(item);

                string metricId = item.Metric.MetricId;
                long timestampUtcMs = item.Sample.TimestampUtc.ToUniversalTime().ToUnixTimeMilliseconds();
                var latest = pendingStates.TryGetValue(metricId, out var staged)
                    ? staged
                    : _latestSampleStates.GetValueOrDefault(metricId);
                bool hasLatest = pendingStates.ContainsKey(metricId) || _latestSampleStates.ContainsKey(metricId);
                bool shouldPersist = item.Sample.Value.HasValue
                    || !hasLatest
                    || latest.Status != item.Sample.Status
                    || timestampUtcMs - latest.TimestampUtcMs >= UnavailableHeartbeatIntervalMs;

                if (!shouldPersist)
                    continue;

                id.Value = metricId;
                key.Value = item.Metric.MetricKey;
                component.Value = item.Metric.Component;
                name.Value = item.Metric.DisplayName;
                unit.Value = item.Metric.Unit;
                updated.Value = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await metricCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                sampleId.Value = metricId;
                timestamp.Value = timestampUtcMs;
                value.Value = item.Sample.Value.HasValue ? item.Sample.Value.Value : DBNull.Value;
                status.Value = (int)item.Sample.Status;
                eventId.Value = item.EventId == Guid.Empty
                    ? Guid.NewGuid().ToString("N")
                    : item.EventId.ToString("N");
                int insertedSamples = await sampleCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                if (insertedSamples > 0)
                {
                    bool advancesLatestState = !hasLatest || timestampUtcMs >= latest.TimestampUtcMs;
                    if (advancesLatestState)
                        pendingStates[metricId] = new LatestSampleState(item.Sample.Status, timestampUtcMs);
                }
            }

            transaction.Commit();

            foreach (var entry in pendingStates)
                _latestSampleStates[entry.Key] = entry.Value;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<TelemetrySample>> ReadSamplesAsync(
        string metricId,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(metricId);
        if (toUtc < fromUtc)
            throw new ArgumentOutOfRangeException(nameof(toUtc), "End time must not precede start time.");

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT TimestampUtcMs, Value, Status
                FROM TelemetrySamples
                WHERE MetricId = $id AND TimestampUtcMs >= $from AND TimestampUtcMs <= $to
                ORDER BY TimestampUtcMs ASC, SampleId ASC;
                """;
            command.Parameters.AddWithValue("$id", metricId);
            command.Parameters.AddWithValue("$from", fromUtc.ToUniversalTime().ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$to", toUtc.ToUniversalTime().ToUnixTimeMilliseconds());

            var samples = new List<TelemetrySample>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var sampleTime = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0));
                double? sampleValue = reader.IsDBNull(1) ? null : reader.GetDouble(1);
                var sampleStatus = (TelemetryValueStatus)reader.GetInt32(2);
                samples.Add(new TelemetrySample(sampleTime, sampleValue, sampleStatus));
            }
            return samples;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<TelemetryMetricDefinition>> ReadMetricDefinitionsAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT MetricId, MetricKey, Component, DisplayName, Unit
                FROM MetricDefinitions
                ORDER BY Component COLLATE NOCASE, DisplayName COLLATE NOCASE, MetricId COLLATE BINARY;
                """;

            var definitions = new List<TelemetryMetricDefinition>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                definitions.Add(new TelemetryMetricDefinition(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4)));
            }
            return definitions;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> DeleteSamplesBeforeAsync(
        DateTimeOffset cutoffUtc,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = "DELETE FROM TelemetrySamples WHERE TimestampUtcMs < $cutoff;";
            command.Parameters.AddWithValue("$cutoff", cutoffUtc.ToUniversalTime().ToUnixTimeMilliseconds());
            int deletedSamples = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            // Keep the database deletion and its in-memory cache refresh atomic. If reading
            // the surviving latest states fails, the transaction rolls back and the cache
            // remains aligned with the database.
            Dictionary<string, LatestSampleState>? refreshedStates = null;
            if (deletedSamples > 0)
                refreshedStates = await ReadLatestSampleStatesAsync(
                    connection, cancellationToken, (SqliteTransaction)transaction).ConfigureAwait(false);

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (refreshedStates is not null)
                ReplaceLatestSampleStates(refreshedStates);

            return deletedSamples;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<string, LatestSampleState>> ReadLatestSampleStatesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT sample.MetricId, sample.TimestampUtcMs, sample.Status
            FROM TelemetrySamples AS sample
            WHERE NOT EXISTS (
                SELECT 1
                FROM TelemetrySamples AS newer
                WHERE newer.MetricId = sample.MetricId
                    AND (
                        newer.TimestampUtcMs > sample.TimestampUtcMs
                        OR (
                            newer.TimestampUtcMs = sample.TimestampUtcMs
                            AND newer.SampleId > sample.SampleId
                        )
                    )
            );
            """;

        var restored = new Dictionary<string, LatestSampleState>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            restored[reader.GetString(0)] = new LatestSampleState(
                (TelemetryValueStatus)reader.GetInt32(2),
                reader.GetInt64(1));
        }

        return restored;
    }

    private void ReplaceLatestSampleStates(
        IReadOnlyDictionary<string, LatestSampleState> restored)
    {
        _latestSampleStates.Clear();
        foreach (var entry in restored)
            _latestSampleStates.Add(entry.Key, entry.Value);
    }

    private readonly record struct LatestSampleState(
        TelemetryValueStatus Status,
        long TimestampUtcMs);

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (!_initialized)
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var pragma = connection.CreateCommand();
            pragma.CommandText = """
                PRAGMA foreign_keys = ON;
                PRAGMA busy_timeout = 5000;
                PRAGMA synchronous = NORMAL;
                """;
            await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static void Validate(TelemetryWrite item)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(item.Metric);
        ArgumentNullException.ThrowIfNull(item.Sample);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.Metric.MetricId);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.Metric.MetricKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.Metric.Component);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.Metric.DisplayName);
        ArgumentNullException.ThrowIfNull(item.Metric.Unit);

        if (!Enum.IsDefined(item.Sample.Status))
            throw new ArgumentOutOfRangeException(nameof(item), "Telemetry status is not a defined enum value.");
        if (item.Sample.Value.HasValue && !double.IsFinite(item.Sample.Value.Value))
            throw new ArgumentOutOfRangeException(nameof(item), "Telemetry values must be finite or null.");
        if (item.Sample.Value.HasValue && !TelemetryValueValidator.IsValid(item.Metric, item.Sample.Value.Value))
            throw new ArgumentOutOfRangeException(nameof(item), "Telemetry value is outside the expected range for its unit.");
        if (item.Sample.Value.HasValue && item.Sample.Status != TelemetryValueStatus.Available)
            throw new ArgumentException("A numeric value must have Available status.", nameof(item));
        if (!item.Sample.Value.HasValue && item.Sample.Status == TelemetryValueStatus.Available)
            throw new ArgumentException("A null value must have a non-Available status.", nameof(item));
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            SqliteConnection.ClearAllPools();
        }
        finally
        {
            // Keep the semaphore alive so concurrent waiters can acquire it and
            // observe _disposed instead of racing into ObjectDisposedException.
            _gate.Release();
        }
    }
}
