using LibreHardwareMonitor.Hardware;

namespace PCMonitorLite.Hardware;

/// <summary>
/// Selects CPU-specific dashboard sensors without treating generic motherboard
/// or embedded-controller readings as processor telemetry.
/// </summary>
internal static class HardwareSensorSelector
{
    public static HardwareSensorSnapshot? FindCpuSensor(
        IReadOnlyList<HardwareSensorSnapshot> sensors,
        SensorType sensorType,
        string preferredName)
    {
        HardwareSensorSnapshot? firstCpuMatch=null;

        foreach(var sensor in sensors)
        {
            if(sensor.SensorType!=sensorType
                ||sensor.UpdateFailed
                ||!sensor.Value.HasValue
                ||!float.IsFinite(sensor.Value.Value))
                continue;

            if(sensor.HardwareType==HardwareType.Cpu)
            {
                firstCpuMatch??=sensor;
                if(sensor.Name.Equals(preferredName,StringComparison.OrdinalIgnoreCase))
                    return sensor;
            }
        }

        if(firstCpuMatch is not null)
            return firstCpuMatch;

        // Some laptops expose CPU temperature/clock through Super I/O or EC.
        // Only accept explicitly CPU-labelled channels; never use a generic
        // motherboard temperature as a CPU fallback.
        foreach(var sensor in sensors)
        {
            if(sensor.HardwareType is not (HardwareType.SuperIO or HardwareType.EmbeddedController)
                ||sensor.SensorType!=sensorType
                ||sensor.UpdateFailed
                ||!sensor.Value.HasValue
                ||!float.IsFinite(sensor.Value.Value))
                continue;

            if(sensor.Name.Contains("CPU",StringComparison.OrdinalIgnoreCase)
                ||sensor.Name.Contains("Processor",StringComparison.OrdinalIgnoreCase))
                return sensor;
        }

        return null;
    }
}
