namespace PCMonitorLite.Telemetry;

/// <summary>
/// Stable metadata for one measurable metric. MetricId must remain stable across display-name changes.
/// </summary>
public sealed record TelemetryMetricDefinition(
    string MetricId,
    string MetricKey,
    string Component,
    string DisplayName,
    string Unit);

public enum TelemetryValueStatus
{
    Available = 0,
    NotDetected = 1,
    Unsupported = 2,
    UpdateFailed = 3,
    TemporarilyUnavailable = 4,
    NotYetReceived = 5
}

/// <summary>
/// One timestamped observation. A missing value is represented by null, never by zero.
/// </summary>
public sealed record TelemetrySample(
    DateTimeOffset TimestampUtc,
    double? Value,
    TelemetryValueStatus Status);

public sealed record TelemetryWrite(
    TelemetryMetricDefinition Metric,
    TelemetrySample Sample,
    Guid EventId = default);
