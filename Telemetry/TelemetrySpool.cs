using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;

namespace PCMonitorLite.Telemetry;

/// <summary>
/// Bounded, crash-resistant disk queue used while the primary telemetry database is unavailable.
/// Each batch is written to a temporary file, flushed to disk, then atomically renamed.
/// </summary>
public sealed class TelemetrySpool
{
    public const long DefaultMaxPendingBytes = 64L * 1024 * 1024;
    public const int DefaultMaxPendingBatches = 4096;

    private readonly string _directory;
    private readonly string _quarantineDirectory;
    private readonly long _maxPendingBytes;
    private readonly int _maxPendingBatches;
    private readonly object _sync = new();
    private readonly SortedDictionary<long, SpoolEntry> _pending = new();
    private readonly HashSet<long> _quarantineBlocked = new();
    private long _pendingBytes;
    private int _quarantinedBatchCount;
    private int _startupRecoveryFailureCount;
    private long _nextSequence = 1;

    public TelemetrySpool(
        string directory,
        long maxPendingBytes = DefaultMaxPendingBytes,
        int maxPendingBatches = DefaultMaxPendingBatches)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPendingBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPendingBatches, 1);

        _directory = Path.GetFullPath(directory);
        _quarantineDirectory = Path.Combine(_directory, "Quarantine");
        _maxPendingBytes = maxPendingBytes;
        _maxPendingBatches = maxPendingBatches;
        Directory.CreateDirectory(_directory);
        Directory.CreateDirectory(_quarantineDirectory);
        _quarantinedBatchCount = Directory.EnumerateFiles(_quarantineDirectory, "*.corrupt").Count();

        foreach (string temporaryFile in Directory.EnumerateFiles(_directory, "*.tmp"))
        {
            try { File.Delete(temporaryFile); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        foreach (string file in Directory.EnumerateFiles(_directory, "*.pending")
                     .OrderBy(path => Path.GetFileNameWithoutExtension(path), StringComparer.Ordinal))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (!long.TryParse(name, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out long sequence)
                || sequence <= 0
                || !string.Equals(
                    name,
                    sequence.ToString("D20", System.Globalization.CultureInfo.InvariantCulture),
                    StringComparison.Ordinal))
            {
                TryQuarantineStartupFile(file);
                continue;
            }

            _nextSequence = sequence == long.MaxValue
                ? long.MaxValue
                : Math.Max(_nextSequence, sequence + 1);

            long length;
            try
            {
                length = new FileInfo(file).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _startupRecoveryFailureCount++;
                continue;
            }

            // Enforce the same bounds during recovery as during normal enqueue. A stale or
            // externally created pending file must not make startup index an unbounded backlog.
            if (_pending.Count >= _maxPendingBatches
                || length > _maxPendingBytes - _pendingBytes)
            {
                TryQuarantineStartupFile(file);
                continue;
            }

            _pending[sequence] = new SpoolEntry(sequence, file, length);
            _pendingBytes += length;
        }

        // If the only maximum-sequence file was quarantined or could not be inspected,
        // there is no pending work that needs its sequence reservation.
        ResetSequenceIfEmpty();
    }

    public int PendingBatchCount
    {
        get { lock (_sync) return _pending.Count; }
    }

    public long PendingBytes
    {
        get { lock (_sync) return _pendingBytes; }
    }

    public int QuarantinedBatchCount
    {
        get { lock (_sync) return _quarantinedBatchCount; }
    }

    public int StartupRecoveryFailureCount => Volatile.Read(ref _startupRecoveryFailureCount);

    public string QuarantineDirectory => _quarantineDirectory;

    public bool TryEnqueue(IReadOnlyCollection<TelemetryWrite> batch, out string? error)
    {
        ArgumentNullException.ThrowIfNull(batch);
        error = null;
        if (batch.Count == 0)
            return true;

        if (batch.Any(write => !IsValidWrite(write)))
        {
            error = "Telemetry spool batch contains an invalid metric or sample.";
            return false;
        }

        byte[] payload;
        try
        {
            payload = JsonSerializer.SerializeToUtf8Bytes(batch);
        }
        catch (Exception ex)
        {
            error = "Could not serialize telemetry batch: " + ex.Message;
            return false;
        }

        lock (_sync)
        {
            if (_pending.Count >= _maxPendingBatches
                || payload.LongLength > _maxPendingBytes - _pendingBytes)
            {
                error = $"Telemetry spool limit reached ({_pending.Count} batches, {_pendingBytes} bytes).";
                return false;
            }

            if (_nextSequence <= 0 || _nextSequence == long.MaxValue)
            {
                error = "Telemetry spool sequence space is exhausted.";
                return false;
            }

            long sequence = _nextSequence++;
            string temporaryPath = Path.Combine(_directory, sequence.ToString("D20", System.Globalization.CultureInfo.InvariantCulture) + ".tmp");
            string pendingPath = Path.Combine(_directory, sequence.ToString("D20", System.Globalization.CultureInfo.InvariantCulture) + ".pending");
            try
            {
                using (var stream = new FileStream(
                    temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    4096, FileOptions.WriteThrough))
                {
                    stream.Write(payload);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(temporaryPath, pendingPath);
                _pending.Add(sequence, new SpoolEntry(sequence, pendingPath, payload.LongLength));
                _pendingBytes += payload.LongLength;
                return true;
            }
            catch (Exception ex)
            {
                string? cleanupFailure = null;
                try
                {
                    if (File.Exists(temporaryPath))
                        File.Delete(temporaryPath);
                }
                catch (Exception cleanupError)
                {
                    cleanupFailure = cleanupError.Message;
                }

                error = "Could not persist telemetry spool batch: " + ex.Message;
                if (cleanupFailure is not null)
                    error += " Temporary-file cleanup also failed: " + cleanupFailure;
                return false;
            }
        }
    }

    public async Task<TelemetrySpoolBatch?> ReadNextAsync(CancellationToken cancellationToken = default)
    {
        SpoolEntry? entry;
        lock (_sync)
        {
            // Prefer every readable batch before retrying quarantine. This prevents repeated
            // filesystem failures from slowing down replay of later durable batches.
            entry = _pending.Values.FirstOrDefault(
                candidate => !_quarantineBlocked.Contains(candidate.Sequence));

            if (entry is null && _quarantineBlocked.Count > 0)
            {
                foreach (long sequence in _quarantineBlocked.ToArray())
                {
                    if (!_pending.TryGetValue(sequence, out var blockedEntry))
                    {
                        _quarantineBlocked.Remove(sequence);
                        continue;
                    }

                    try
                    {
                        QuarantineEntry(blockedEntry);
                        _quarantineBlocked.Remove(sequence);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Keep the original file intact. A later call retries after other
                        // readable batches have been processed.
                    }
                }

                entry = _pending.Values.FirstOrDefault(
                    candidate => !_quarantineBlocked.Contains(candidate.Sequence));
            }
        }

        if (entry is null)
            return null;

        byte[] payload = await File.ReadAllBytesAsync(entry.Path, cancellationToken).ConfigureAwait(false);
        TelemetryWrite[]? writes;
        try
        {
            writes = JsonSerializer.Deserialize<TelemetryWrite[]>(payload);
            if (writes is null || writes.Length == 0 || writes.Any(write => !IsValidWrite(write)))
            {
                throw new InvalidDataException(
                    $"Telemetry spool batch {entry.Sequence} is empty or contains incomplete records.");
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            lock (_sync)
            {
                if (_pending.TryGetValue(entry.Sequence, out var current)
                    && string.Equals(current.Path, entry.Path, StringComparison.Ordinal))
                {
                    try
                    {
                        QuarantineEntry(current);
                    }
                    catch (Exception quarantineError) when (
                        quarantineError is IOException or UnauthorizedAccessException)
                    {
                        _quarantineBlocked.Add(entry.Sequence);
                        throw new TelemetrySpoolQuarantineException(
                            entry.Sequence,
                            "Telemetry spool batch is corrupt, but quarantine is currently unavailable. The original file was retained.",
                            quarantineError);
                    }
                }
            }

            throw new TelemetrySpoolCorruptBatchException(
                entry.Sequence,
                "Telemetry spool batch was moved to quarantine because its contents are corrupt.",
                ex);
        }

        return new TelemetrySpoolBatch(entry.Sequence, entry.Path, entry.Length, writes);
    }

    public void Remove(TelemetrySpoolBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        lock (_sync)
        {
            if (!_pending.TryGetValue(batch.Sequence, out var entry))
                return;

            File.Delete(entry.Path);
            _pending.Remove(batch.Sequence);
            _pendingBytes = Math.Max(0, _pendingBytes - entry.Length);
            ResetSequenceIfEmpty();
        }
    }

    private static bool IsValidWrite(TelemetryWrite? write)
    {
        if (write?.Metric is null || write.Sample is null || write.EventId == Guid.Empty)
            return false;

        var metric = write.Metric;
        var sample = write.Sample;
        if (string.IsNullOrWhiteSpace(metric.MetricId)
            || string.IsNullOrWhiteSpace(metric.MetricKey)
            || string.IsNullOrWhiteSpace(metric.Component)
            || string.IsNullOrWhiteSpace(metric.DisplayName)
            || metric.Unit is null
            || !Enum.IsDefined(sample.Status)
            || (sample.Value.HasValue && !TelemetryValueValidator.IsValid(metric, sample.Value.Value)))
        {
            return false;
        }

        return sample.Value.HasValue
            ? sample.Status == TelemetryValueStatus.Available
            : sample.Status != TelemetryValueStatus.Available;
    }

    private void QuarantineEntry(SpoolEntry entry)
    {
        if (!_pending.ContainsKey(entry.Sequence))
            return;

        string destination = BuildQuarantinePath(entry.Sequence);
        File.Move(entry.Path, destination);
        _pending.Remove(entry.Sequence);
        _pendingBytes = Math.Max(0, _pendingBytes - entry.Length);
        _quarantinedBatchCount++;
        ResetSequenceIfEmpty();
    }

    private void ResetSequenceIfEmpty()
    {
        if (_pending.Count == 0 && _nextSequence == long.MaxValue)
            _nextSequence = 1;
    }

    private void QuarantineFile(string path)
    {
        string destination = BuildQuarantinePath(null);
        File.Move(path, destination);
        _quarantinedBatchCount++;
    }

    private void TryQuarantineStartupFile(string path)
    {
        try
        {
            QuarantineFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Preserve the original file and allow the application to start. The failure
            // remains observable so diagnostics can report that recovery was incomplete.
            Interlocked.Increment(ref _startupRecoveryFailureCount);
        }
    }

    private string BuildQuarantinePath(long? sequence)
    {
        string prefix = sequence.HasValue
            ? sequence.Value.ToString("D20", System.Globalization.CultureInfo.InvariantCulture)
            : "unknown";
        string suffix = Guid.NewGuid().ToString("N");
        return Path.Combine(_quarantineDirectory, $"{prefix}-{suffix}.corrupt");
    }

    private sealed record SpoolEntry(long Sequence, string Path, long Length);
}

public sealed record TelemetrySpoolBatch(
    long Sequence,
    string Path,
    long Length,
    IReadOnlyList<TelemetryWrite> Writes);

/// <summary>
/// Indicates that a durable spool file was malformed and has been moved to quarantine.
/// </summary>
public sealed class TelemetrySpoolCorruptBatchException : IOException
{
    public TelemetrySpoolCorruptBatchException(long sequence, string message, Exception innerException)
        : base(message, innerException)
    {
        Sequence = sequence;
    }

    public long Sequence { get; }
}

/// <summary>
/// Indicates that a corrupt durable batch could not be moved to quarantine.
/// The original file is retained and later batches remain readable.
/// </summary>
public sealed class TelemetrySpoolQuarantineException : IOException
{
    public TelemetrySpoolQuarantineException(long sequence, string message, Exception innerException)
        : base(message, innerException)
    {
        Sequence = sequence;
    }

    public long Sequence { get; }
}
