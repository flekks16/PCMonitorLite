namespace PCMonitorLite;

public static class ProcessCpuCalculator
{
    /// <summary>
    /// Calculates a process's percentage of total logical-processor capacity.
    /// </summary>
    public static double CalculatePercent(
        TimeSpan currentCpuTime,
        TimeSpan previousCpuTime,
        double elapsedSeconds,
        int processorCount)
    {
        if (!double.IsFinite(elapsedSeconds)
            || elapsedSeconds <= 0
            || processorCount <= 0)
        {
            return 0;
        }

        double cpuSeconds = (currentCpuTime - previousCpuTime).TotalSeconds;
        if (!double.IsFinite(cpuSeconds) || cpuSeconds <= 0)
            return 0;

        double percent = cpuSeconds / elapsedSeconds / processorCount * 100;
        return double.IsFinite(percent) ? Math.Clamp(percent, 0, 100) : 0;
    }
}
