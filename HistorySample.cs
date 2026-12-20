namespace PCMonitorLite;

public sealed record HistorySample(DateTime TimestampUtc, double? CpuLoad, double? GpuLoad, string SessionId);
