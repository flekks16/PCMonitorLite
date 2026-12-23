using LibreHardwareMonitor.Hardware;
using PCMonitorLite.Hardware;
using Xunit;

namespace PCMonitorLite.Tests;

public sealed class HardwareSensorSelectorTests
{
    [Fact]
    public void FindCpuSensor_PrefersNamedCpuHardwareSensor()
    {
        var sensors=new[]
        {
            Sensor(HardwareType.Cpu,"CPU Core #1",SensorType.Temperature,72f),
            Sensor(HardwareType.Cpu,"CPU Package",SensorType.Temperature,68f),
            Sensor(HardwareType.SuperIO,"CPU Temperature",SensorType.Temperature,65f)
        };

        var selected=HardwareSensorSelector.FindCpuSensor(sensors,SensorType.Temperature,"CPU Package");

        Assert.Same(sensors[1],selected);
    }

    [Theory]
    [InlineData(HardwareType.SuperIO)]
    [InlineData(HardwareType.EmbeddedController)]
    public void FindCpuSensor_UsesExplicitlyCpuLabelledFallback(HardwareType hardwareType)
    {
        var expected=Sensor(hardwareType,"CPU Temperature",SensorType.Temperature,66f);

        var selected=HardwareSensorSelector.FindCpuSensor(
            new[]{expected},SensorType.Temperature,"CPU Package");

        Assert.Same(expected,selected);
    }

    [Fact]
    public void FindCpuSensor_DoesNotUseGenericMotherboardTemperature()
    {
        var motherboard=Sensor(HardwareType.Motherboard,"Temperature #1",SensorType.Temperature,44f);
        var superIo=Sensor(HardwareType.SuperIO,"System Temperature",SensorType.Temperature,43f);

        var selected=HardwareSensorSelector.FindCpuSensor(
            new[]{motherboard,superIo},SensorType.Temperature,"CPU Package");

        Assert.Null(selected);
    }

    [Fact]
    public void FindCpuSensor_SkipsFailedAndUnavailableCpuFallbacks()
    {
        var failed=Sensor(HardwareType.SuperIO,"CPU Temperature",SensorType.Temperature,70f,updateFailed:true);
        var unavailable=Sensor(HardwareType.EmbeddedController,"CPU Temperature",SensorType.Temperature,null);
        var valid=Sensor(HardwareType.EmbeddedController,"CPU Package",SensorType.Temperature,67f);

        var selected=HardwareSensorSelector.FindCpuSensor(
            new[]{failed,unavailable,valid},SensorType.Temperature,"CPU Package");

        Assert.Same(valid,selected);
    }

    private static HardwareSensorSnapshot Sensor(
        HardwareType hardwareType,
        string name,
        SensorType sensorType,
        float? value,
        bool updateFailed=false)
        =>new("test/"+name,hardwareType,hardwareType.ToString(),name,sensorType,"",value,updateFailed);
}
