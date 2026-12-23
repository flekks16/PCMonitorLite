using LibreHardwareMonitor.Hardware;
using PCMonitorLite.Hardware;
using Xunit;

namespace PCMonitorLite.Tests;

public sealed class GpuMemorySensorSelectorTests
{
    [Fact]
    public void Select_PrefersDedicatedAndSharedD3DSensors()
    {
        var sensors=new[]
        {
            Sensor(HardwareType.GpuAmd,"AMD Radeon","GPU Memory Used",SensorType.SmallData,1200f),
            Sensor(HardwareType.GpuAmd,"AMD Radeon","GPU Memory Total",SensorType.SmallData,8192f),
            Sensor(HardwareType.GpuAmd,"AMD Radeon","D3D Dedicated Memory Used",SensorType.SmallData,1400f),
            Sensor(HardwareType.GpuAmd,"AMD Radeon","D3D Dedicated Memory Total",SensorType.SmallData,8192f),
            Sensor(HardwareType.GpuAmd,"AMD Radeon","D3D Shared Memory Used",SensorType.SmallData,256f),
            Sensor(HardwareType.GpuAmd,"AMD Radeon","D3D Shared Memory Total",SensorType.SmallData,8192f)
        };

        var selected=GpuMemorySensorSelector.Select(sensors,HardwareType.GpuAmd,"AMD Radeon");

        Assert.Same(sensors[2],selected.DedicatedUsed);
        Assert.Same(sensors[3],selected.DedicatedTotal);
        Assert.Same(sensors[4],selected.SharedUsed);
        Assert.Same(sensors[5],selected.SharedTotal);
    }

    [Fact]
    public void Select_UsesNvidiaD3DUsageAndNvApiDedicatedCapacity()
    {
        var sensors=new[]
        {
            Sensor(HardwareType.GpuNvidia,"NVIDIA GeForce","GPU Memory Used",SensorType.SmallData,2048f),
            Sensor(HardwareType.GpuNvidia,"NVIDIA GeForce","GPU Memory Total",SensorType.SmallData,4096f),
            Sensor(HardwareType.GpuNvidia,"NVIDIA GeForce","D3D Dedicated Memory Used",SensorType.SmallData,2300f),
            Sensor(HardwareType.GpuNvidia,"NVIDIA GeForce","D3D Shared Memory Used",SensorType.SmallData,180f)
        };

        var selected=GpuMemorySensorSelector.Select(sensors,HardwareType.GpuNvidia,"NVIDIA GeForce");

        Assert.Same(sensors[2],selected.DedicatedUsed);
        Assert.Same(sensors[1],selected.DedicatedTotal);
        Assert.Same(sensors[3],selected.SharedUsed);
        Assert.Null(selected.SharedTotal);
    }

    [Fact]
    public void Select_FallsBackToGenericDedicatedSensorsWhenD3DIsUnavailable()
    {
        var sensors=new[]
        {
            Sensor(HardwareType.GpuIntel,"Intel GPU","GPU Memory Used",SensorType.SmallData,512f),
            Sensor(HardwareType.GpuIntel,"Intel GPU","GPU Memory Total",SensorType.SmallData,2048f)
        };

        var selected=GpuMemorySensorSelector.Select(sensors,HardwareType.GpuIntel,"Intel GPU");

        Assert.Same(sensors[0],selected.DedicatedUsed);
        Assert.Same(sensors[1],selected.DedicatedTotal);
        Assert.Null(selected.SharedUsed);
        Assert.Null(selected.SharedTotal);
    }

    [Fact]
    public void Select_DoesNotMixSensorsFromDifferentAdapters()
    {
        var sensors=new[]
        {
            Sensor(HardwareType.GpuNvidia,"GPU A","D3D Dedicated Memory Used",SensorType.SmallData,1000f),
            Sensor(HardwareType.GpuNvidia,"GPU B","D3D Dedicated Memory Used",SensorType.SmallData,2000f),
            Sensor(HardwareType.GpuNvidia,"GPU B","D3D Shared Memory Used",SensorType.SmallData,300f)
        };

        var selected=GpuMemorySensorSelector.Select(sensors,HardwareType.GpuNvidia,"GPU B");

        Assert.Same(sensors[1],selected.DedicatedUsed);
        Assert.Same(sensors[2],selected.SharedUsed);
    }

    [Fact]
    public void Select_SkipsFailedUnavailableAndInvalidSensors()
    {
        var sensors=new[]
        {
            Sensor(HardwareType.GpuAmd,"AMD GPU","D3D Dedicated Memory Used",SensorType.SmallData,1200f,updateFailed:true),
            Sensor(HardwareType.GpuAmd,"AMD GPU","D3D Dedicated Memory Used",SensorType.SmallData,null),
            Sensor(HardwareType.GpuAmd,"AMD GPU","D3D Dedicated Memory Used",SensorType.SmallData,float.NaN),
            Sensor(HardwareType.GpuAmd,"AMD GPU","GPU Memory Used",SensorType.SmallData,800f)
        };

        var selected=GpuMemorySensorSelector.Select(sensors,HardwareType.GpuAmd,"AMD GPU");

        Assert.Same(sensors[3],selected.DedicatedUsed);
    }

    private static HardwareSensorSnapshot Sensor(
        HardwareType hardwareType,
        string hardwareName,
        string name,
        SensorType sensorType,
        float? value,
        bool updateFailed=false)
        =>new("test/"+hardwareName+"/"+name,hardwareType,hardwareName,name,sensorType,"",value,updateFailed);
}
