namespace PCMonitorLite.Telemetry;

/// <summary>
/// Persistent storage contract shared by all telemetry sources and graph views.
/// </summary>
public interface ITelemetryStore : IAsyncDisposable
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task SaveBatchAsync(
        IReadOnlyCollection<TelemetryWrite> batch,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TelemetryMetricDefinition>> ReadMetricDefinitionsAsync(
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TelemetrySample>> ReadSamplesAsync(
        string metricId,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken = default);

    Task<int> DeleteSamplesBeforeAsync(
        DateTimeOffset cutoffUtc,
        CancellationToken cancellationToken = default);
}
