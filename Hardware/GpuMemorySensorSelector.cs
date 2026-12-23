using LibreHardwareMonitor.Hardware;

namespace PCMonitorLite.Hardware;

internal sealed record GpuMemorySensorSelection(
    HardwareSensorSnapshot? DedicatedUsed,
    HardwareSensorSnapshot? DedicatedTotal,
    HardwareSensorSnapshot? SharedUsed,
    HardwareSensorSnapshot? SharedTotal);

internal static class GpuMemorySensorSelector
{
    public static GpuMemorySensorSelection Select(
        IReadOnlyList<HardwareSensorSnapshot> sensors,
        HardwareType hardwareType,
        string hardwareName)
    {
        ArgumentNullException.ThrowIfNull(sensors);
        ArgumentException.ThrowIfNullOrWhiteSpace(hardwareName);

        return new GpuMemorySensorSelection(
            Find(sensors,hardwareType,hardwareName,"D3D Dedicated Memory Used","GPU Memory Used"),
            Find(sensors,hardwareType,hardwareName,"D3D Dedicated Memory Total","GPU Memory Total"),
            Find(sensors,hardwareType,hardwareName,"D3D Shared Memory Used"),
            Find(sensors,hardwareType,hardwareName,"D3D Shared Memory Total"));
    }

    private static HardwareSensorSnapshot? Find(
        IReadOnlyList<HardwareSensorSnapshot> sensors,
        HardwareType hardwareType,
        string hardwareName,
        params string[] sensorNames)
    {
        foreach(string sensorName in sensorNames)
        {
            foreach(var sensor in sensors)
            {
                if(sensor.HardwareType==hardwareType
                    &&string.Equals(sensor.HardwareName,hardwareName,StringComparison.Ordinal)
                    &&string.Equals(sensor.Name,sensorName,StringComparison.OrdinalIgnoreCase)
                    &&sensor.SensorType is SensorType.SmallData or SensorType.Data
                    &&!sensor.UpdateFailed
                    &&sensor.Value.HasValue
                    &&float.IsFinite(sensor.Value.Value)
                    &&sensor.Value.Value>=0)
                    return sensor;
            }
        }

        return null;
    }
}
