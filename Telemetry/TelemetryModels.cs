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


/// <summary>
/// Validates finite telemetry values against the semantics of their persisted unit.
/// Unknown and legitimately signed units are intentionally left unrestricted.
/// </summary>
public static class TelemetryValueValidator
{
    public static bool IsValid(TelemetryMetricDefinition metric, double value)
    {
        ArgumentNullException.ThrowIfNull(metric);
        if (!double.IsFinite(value))
            return false;

        return metric.Unit switch
        {
            "%" => value is >= 0d and <= 100d,
            "GB" or "MB" or "RPM" or "MHz" or "Hz" or "B/s" or "ms" or "s"
                or "L/h" or "mWh" or "dBA" or "µS/cm" => value >= 0d,
            _ => true
        };
    }
}
