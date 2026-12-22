using PCMonitorLite.Telemetry;
using Xunit;

namespace PCMonitorLite.Tests;

public sealed class TelemetryValueValidatorTests
{
    [Theory]
    [InlineData("%", 0d, true)]
    [InlineData("%", 100d, true)]
    [InlineData("%", -0.1d, false)]
    [InlineData("%", 100.1d, false)]
    [InlineData("GB", 0d, true)]
    [InlineData("GB", -1d, false)]
    [InlineData("RPM", -1d, false)]
    [InlineData("MHz", -1d, false)]
    [InlineData("B/s", -1d, false)]
    [InlineData("ms", -1d, false)]
    [InlineData("°C", -10d, true)]
    [InlineData("V", -1d, true)]
    [InlineData("A", -1d, true)]
    [InlineData("custom-unit", -1d, true)]
    [InlineData("GB", double.NaN, false)]
    [InlineData("%", double.PositiveInfinity, false)]
    public void IsValid_EnforcesKnownMetricRangesAndPreservesUnknownOrSignedUnits(
        string unit, double value, bool expected)
    {
        var metric = new TelemetryMetricDefinition(
            "metric-id", "metric-key", "component", "display name", unit);

        Assert.Equal(expected, TelemetryValueValidator.IsValid(metric, value));
    }
}
