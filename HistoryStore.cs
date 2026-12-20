using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace PCMonitorLite;

public sealed class HistoryStore : IAsyncDisposable
{
    private readonly Channel<HistorySample> _channel = Channel.CreateBounded<HistorySample>(
        new BoundedChannelOptions(2048)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
    private string? _databasePath;
    private Task? _writerTask;
    private int _droppedSamples;
    public int DroppedSamples => Volatile.Read(ref _droppedSamples);

    public async Task<IReadOnlyList<HistorySample>> InitializeAsync(CancellationToken cancellationToken = default)
    {
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCMonitorLite");
        Directory.CreateDirectory(directory);
        _databasePath = Path.Combine(directory, "history.db");
        await using (var connection = await OpenConnectionAsync(cancellationToken))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                CREATE TABLE IF NOT EXISTS HistorySamples (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    TimestampUtc TEXT NOT NULL,
                    CpuLoad REAL NULL,
                    GpuLoad REAL NULL,
                    SessionId TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_HistorySamples_TimestampUtc ON HistorySamples(TimestampUtc);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        var samples = new List<HistorySample>();
        await using (var connection = await OpenConnectionAsync(cancellationToken))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT TimestampUtc, CpuLoad, GpuLoad, SessionId
                FROM HistorySamples
                WHERE TimestampUtc >= $cutoff
                ORDER BY TimestampUtc ASC;
                """;
            command.Parameters.AddWithValue("$cutoff", DateTime.UtcNow.AddMinutes(-15).ToString("O"));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!DateTime.TryParse(reader.GetString(0), null,
                        System.Globalization.DateTimeStyles.RoundtripKind, out var timestamp))
                    continue;
                samples.Add(new HistorySample(timestamp.ToUniversalTime(),
                    reader.IsDBNull(1) ? null : reader.GetDouble(1),
                    reader.IsDBNull(2) ? null : reader.GetDouble(2),
                    reader.GetString(3)));
            }
        }
        _writerTask = Task.Run(WriterLoopAsync);
        return samples;
    }

    public void Enqueue(HistorySample sample)
    {
        if (!_channel.Writer.TryWrite(sample))
            Interlocked.Increment(ref _droppedSamples);
    }

    private async Task WriterLoopAsync()
    {
        await using var connection = await OpenConnectionAsync(CancellationToken.None);
        var batch = new List<HistorySample>(16);
        Task<bool>? waitForData = null;
        DateTime lastCleanupUtc = DateTime.UtcNow;
        while (true)
        {
            waitForData ??= _channel.Reader.WaitToReadAsync().AsTask();
            Task delay = Task.Delay(TimeSpan.FromSeconds(5));
            Task completed = await Task.WhenAny(waitForData, delay);
            if (completed == waitForData)
            {
                bool canRead = await waitForData;
                waitForData = null;
                if (!canRead)
                {
                    while (_channel.Reader.TryRead(out var remaining))
                        batch.Add(remaining);
                    if (batch.Count > 0)
                        await WriteBatchAsync(connection, batch);
                    break;
                }
                while (batch.Count < 100 && _channel.Reader.TryRead(out var sample))
                    batch.Add(sample);
            }
            else
            {
                while (batch.Count < 100 && _channel.Reader.TryRead(out var sample))
                    batch.Add(sample);
            }
            if (batch.Count >= 5 || (batch.Count > 0 && completed == delay))
            {
                await WriteBatchAsync(connection, batch);
                if ((DateTime.UtcNow - lastCleanupUtc).TotalHours >= 1)
                {
                    await CleanupAsync(connection);
                    lastCleanupUtc = DateTime.UtcNow;
                }
            }
        }
        await CleanupAsync(connection);
        await using var checkpoint = connection.CreateCommand();
        checkpoint.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
        await checkpoint.ExecuteNonQueryAsync();
    }

    private static async Task WriteBatchAsync(SqliteConnection connection, List<HistorySample> batch)
    {
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            INSERT INTO HistorySamples (TimestampUtc, CpuLoad, GpuLoad, SessionId)
            VALUES ($timestamp, $cpu, $gpu, $session);
            """;
        var timestamp = command.Parameters.Add("$timestamp", SqliteType.Text);
        var cpu = command.Parameters.Add("$cpu", SqliteType.Real);
        var gpu = command.Parameters.Add("$gpu", SqliteType.Real);
        var session = command.Parameters.Add("$session", SqliteType.Text);
        foreach (var sample in batch)
        {
            timestamp.Value = sample.TimestampUtc.ToUniversalTime().ToString("O");
            cpu.Value = sample.CpuLoad.HasValue ? sample.CpuLoad.Value : DBNull.Value;
            gpu.Value = sample.GpuLoad.HasValue ? sample.GpuLoad.Value : DBNull.Value;
            session.Value = sample.SessionId;
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
        batch.Clear();
    }

    private static async Task CleanupAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM HistorySamples WHERE TimestampUtc < $cutoff;";
        command.Parameters.AddWithValue("$cutoff", DateTime.UtcNow.AddHours(-24).ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        if (_databasePath is null)
            throw new InvalidOperationException("History database has not been initialized.");
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout=3000; PRAGMA synchronous=NORMAL;";
        await command.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Writer.TryComplete();
        if (_writerTask is not null)
            await _writerTask;
    }
}
