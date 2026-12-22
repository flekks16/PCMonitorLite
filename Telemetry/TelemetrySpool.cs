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
    private readonly long _maxPendingBytes;
    private readonly int _maxPendingBatches;
    private readonly object _sync = new();
    private readonly SortedDictionary<long, SpoolEntry> _pending = new();
    private long _pendingBytes;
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
        _maxPendingBytes = maxPendingBytes;
        _maxPendingBatches = maxPendingBatches;
        Directory.CreateDirectory(_directory);

        foreach (string temporaryFile in Directory.EnumerateFiles(_directory, "*.tmp"))
        {
            try { File.Delete(temporaryFile); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        foreach (string file in Directory.EnumerateFiles(_directory, "*.pending"))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (!long.TryParse(name, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out long sequence))
                continue;

            long length = new FileInfo(file).Length;
            _pending[sequence] = new SpoolEntry(sequence, file, length);
            _pendingBytes += length;
            _nextSequence = Math.Max(_nextSequence, sequence + 1);
        }
    }

    public int PendingBatchCount
    {
        get { lock (_sync) return _pending.Count; }
    }

    public long PendingBytes
    {
        get { lock (_sync) return _pendingBytes; }
    }

    public bool TryEnqueue(IReadOnlyCollection<TelemetryWrite> batch, out string? error)
    {
        ArgumentNullException.ThrowIfNull(batch);
        error = null;
        if (batch.Count == 0)
            return true;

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
                try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
                catch (Exception cleanupError) { error = cleanupError.Message; }
                error ??= "Could not persist telemetry spool batch: " + ex.Message;
                return false;
            }
        }
    }

    public async Task<TelemetrySpoolBatch?> ReadNextAsync(CancellationToken cancellationToken = default)
    {
        SpoolEntry? entry;
        lock (_sync)
            entry = _pending.Count == 0 ? null : _pending.First().Value;

        if (entry is null)
            return null;

        byte[] payload = await File.ReadAllBytesAsync(entry.Path, cancellationToken).ConfigureAwait(false);
        var writes = JsonSerializer.Deserialize<TelemetryWrite[]>(payload);
        if (writes is null || writes.Length == 0)
            throw new InvalidDataException($"Telemetry spool batch {entry.Sequence} is empty or invalid.");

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
        }
    }

    private sealed record SpoolEntry(long Sequence, string Path, long Length);
}

public sealed record TelemetrySpoolBatch(
    long Sequence,
    string Path,
    long Length,
    IReadOnlyList<TelemetryWrite> Writes);
