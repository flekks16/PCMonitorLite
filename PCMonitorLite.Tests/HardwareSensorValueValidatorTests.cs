using LibreHardwareMonitor.Hardware;
using PCMonitorLite.Hardware;
using Xunit;

namespace PCMonitorLite.Tests;

public sealed class HardwareSensorValueValidatorTests
{
    [Theory]
    [InlineData(SensorType.Load, 0f, true)]
    [InlineData(SensorType.Load, 100f, true)]
    [InlineData(SensorType.Load, -0.1f, false)]
    [InlineData(SensorType.Load, 100.1f, false)]
    [InlineData(SensorType.Control, 50f, true)]
    [InlineData(SensorType.Humidity, 101f, false)]
    [InlineData(SensorType.Data, 0f, true)]
    [InlineData(SensorType.Power, 0f, true)]
    [InlineData(SensorType.Data, -1f, false)]
    [InlineData(SensorType.SmallData, -0.5f, false)]
    [InlineData(SensorType.Fan, 1800f, true)]
    [InlineData(SensorType.Fan, -1f, false)]
    [InlineData(SensorType.Clock, 4200f, true)]
    [InlineData(SensorType.Clock, -1f, false)]
    [InlineData(SensorType.Temperature, -15f, true)]
    [InlineData(SensorType.Voltage, -0.5f, true)]
    [InlineData(SensorType.Load, float.NaN, false)]
    [InlineData(SensorType.Temperature, float.PositiveInfinity, false)]
    public void IsValid_RejectsOutOfRangeValuesWithoutRejectingLegitimateSignedMetrics(
        SensorType sensorType, float value, bool expected)
    {
        Assert.Equal(expected, HardwareSensorValueValidator.IsValid(sensorType, value));
    }
}
