using PCMonitorLite;
using Xunit;

namespace PCMonitorLite.Tests;

public sealed class ProcessCpuCalculatorTests
{
    [Theory]
    [InlineData(3, 0, 3, 8, 12.5)]
    [InlineData(3, 0, 3, 6, 16.666666666666668)]
    [InlineData(12, 0, 3, 8, 50)]
    [InlineData(24, 0, 3, 8, 100)]
    public void CalculatePercent_ReturnsNormalizedMachineCapacity(
        double currentCpuSeconds,
        double previousCpuSeconds,
        double elapsedSeconds,
        int processorCount,
        double expected)
    {
        double actual = ProcessCpuCalculator.CalculatePercent(
            TimeSpan.FromSeconds(currentCpuSeconds),
            TimeSpan.FromSeconds(previousCpuSeconds),
            elapsedSeconds,
            processorCount);

        Assert.Equal(expected, actual, 6);
    }

    [Theory]
    [InlineData(3, 3, 3, 8)]
    [InlineData(2, 3, 3, 8)]
    [InlineData(3, 0, 0, 8)]
    [InlineData(3, 0, -1, 8)]
    [InlineData(3, 0, 3, 0)]
    public void CalculatePercent_ReturnsZeroForInvalidOrNonPositiveIntervals(
        double currentCpuSeconds,
        double previousCpuSeconds,
        double elapsedSeconds,
        int processorCount)
    {
        double actual = ProcessCpuCalculator.CalculatePercent(
            TimeSpan.FromSeconds(currentCpuSeconds),
            TimeSpan.FromSeconds(previousCpuSeconds),
            elapsedSeconds,
            processorCount);

        Assert.Equal(0, actual);
    }

    [Fact]
    public void CalculatePercent_ClampsValuesAboveTotalMachineCapacity()
    {
        double actual = ProcessCpuCalculator.CalculatePercent(
            TimeSpan.FromSeconds(30),
            TimeSpan.Zero,
            elapsedSeconds: 1,
            processorCount: 8);

        Assert.Equal(100, actual);
    }
}
