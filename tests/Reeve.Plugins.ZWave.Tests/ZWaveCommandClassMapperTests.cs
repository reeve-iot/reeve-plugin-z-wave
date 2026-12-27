using Reeve.Adapters.ZWave.Contracts;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public class ZWaveCommandClassMapperTests
{
    [Fact]
    public void MapSwitchBinary_MapsToStateFeature()
    {
        var envelope = new ZwaveValueUpdateEnvelope(
            AdapterInstanceId: "test",
            NodeId: 1,
            CommandClassName: "Switch Binary",
            CommandClass: 0x25,
            Endpoint: null,
            Property: "currentValue",
            PropertyKey: null,
            Value: true,
            Unit: null,
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: 1);

        var mapped = ZWaveCommandClassMapper.TryMap(envelope);

        Assert.NotNull(mapped);
        Assert.Equal("state", mapped.FeatureKey);
        Assert.Equal(true, mapped.Value);
        Assert.Equal("switch", mapped.DeviceCategory);
    }

    [Fact]
    public void MapSwitchMultilevel_MapsToBrightnessFeature()
    {
        var envelope = new ZwaveValueUpdateEnvelope(
            AdapterInstanceId: "test",
            NodeId: 2,
            CommandClassName: "Switch Multilevel",
            CommandClass: 0x26,
            Endpoint: null,
            Property: "currentValue",
            PropertyKey: null,
            Value: 75,
            Unit: null,
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: 2);

        var mapped = ZWaveCommandClassMapper.TryMap(envelope);

        Assert.NotNull(mapped);
        Assert.Equal("brightness", mapped.FeatureKey);
        Assert.Equal(75, mapped.Value);
        Assert.Equal("%", mapped.Unit);
        Assert.Equal("light", mapped.DeviceCategory);
    }

    [Fact]
    public void MapColorSwitch_MapsToColorFeature()
    {
        var envelope = new ZwaveValueUpdateEnvelope(
            AdapterInstanceId: "test",
            NodeId: 3,
            CommandClassName: "Color Switch",
            CommandClass: 0x33,
            Endpoint: null,
            Property: "currentColor",
            PropertyKey: "2",
            Value: 255,
            Unit: null,
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: 3,
            PropertyKeyName: "Red");

        var mapped = ZWaveCommandClassMapper.TryMap(envelope);

        Assert.NotNull(mapped);
        Assert.Equal("color_red", mapped.FeatureKey);
        Assert.Equal(255, mapped.Value);
        Assert.Equal("light", mapped.DeviceCategory);
    }

    [Fact]
    public void MapThermostatSetpoint_MapsToSetpointFeature()
    {
        var envelope = new ZwaveValueUpdateEnvelope(
            AdapterInstanceId: "test",
            NodeId: 4,
            CommandClassName: "Thermostat Setpoint",
            CommandClass: 0x43,
            Endpoint: null,
            Property: "setpoint",
            PropertyKey: "1",
            Value: 21.5,
            Unit: "°C",
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: 4);

        var mapped = ZWaveCommandClassMapper.TryMap(envelope);

        Assert.NotNull(mapped);
        Assert.Equal("setpoint:1", mapped.FeatureKey);
        Assert.Equal(21.5, mapped.Value);
        Assert.Equal("°C", mapped.Unit);
        Assert.Equal("climate", mapped.DeviceCategory);
    }

    [Fact]
    public void MapThermostatMode_MapsToSystemModeFeature()
    {
        var envelope = new ZwaveValueUpdateEnvelope(
            AdapterInstanceId: "test",
            NodeId: 4,
            CommandClassName: "Thermostat Mode",
            CommandClass: 0x40,
            Endpoint: null,
            Property: "mode",
            PropertyKey: null,
            Value: "heat",
            Unit: null,
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: 5);

        var mapped = ZWaveCommandClassMapper.TryMap(envelope);

        Assert.NotNull(mapped);
        Assert.Equal("system_mode", mapped.FeatureKey);
        Assert.Equal("heat", mapped.Value);
        Assert.Equal("climate", mapped.DeviceCategory);
    }

    [Fact]
    public void MapSensorMultilevel_Temperature_MapsCorrectly()
    {
        var envelope = new ZwaveValueUpdateEnvelope(
            AdapterInstanceId: "test",
            NodeId: 5,
            CommandClassName: "Sensor Multilevel",
            CommandClass: 0x31,
            Endpoint: null,
            Property: "Air temperature",
            PropertyKey: "Air temperature",
            Value: 22.5,
            Unit: "°C",
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: 6);

        var mapped = ZWaveCommandClassMapper.TryMap(envelope);

        Assert.NotNull(mapped);
        Assert.Equal("temperature", mapped.FeatureKey);
        Assert.Equal(22.5, mapped.Value);
        Assert.Equal("°C", mapped.Unit);
        Assert.Equal("sensor", mapped.DeviceCategory);
    }

    [Fact]
    public void MapSensorMultilevel_Humidity_MapsCorrectly()
    {
        var envelope = new ZwaveValueUpdateEnvelope(
            AdapterInstanceId: "test",
            NodeId: 5,
            CommandClassName: "Sensor Multilevel",
            CommandClass: 0x31,
            Endpoint: null,
            Property: "Humidity",
            PropertyKey: "Humidity",
            Value: 65,
            Unit: "%",
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: 7);

        var mapped = ZWaveCommandClassMapper.TryMap(envelope);

        Assert.NotNull(mapped);
        Assert.Equal("humidity", mapped.FeatureKey);
        Assert.Equal(65, mapped.Value);
        Assert.Equal("%", mapped.Unit);
        Assert.Equal("sensor", mapped.DeviceCategory);
    }

    [Fact]
    public void MapSensorMultilevel_Illuminance_MapsCorrectly()
    {
        var envelope = new ZwaveValueUpdateEnvelope(
            AdapterInstanceId: "test",
            NodeId: 5,
            CommandClassName: "Sensor Multilevel",
            CommandClass: 0x31,
            Endpoint: null,
            Property: "Illuminance",
            PropertyKey: "Illuminance",
            Value: 850,
            Unit: "lx",
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: 8);

        var mapped = ZWaveCommandClassMapper.TryMap(envelope);

        Assert.NotNull(mapped);
        Assert.Equal("illuminance", mapped.FeatureKey);
        Assert.Equal(850, mapped.Value);
        Assert.Equal("lx", mapped.Unit);
        Assert.Equal("sensor", mapped.DeviceCategory);
    }

    [Fact]
    public void MapNotification_DoorState_MapsToContact()
    {
        var envelope = new ZwaveValueUpdateEnvelope(
            AdapterInstanceId: "test",
            NodeId: 6,
            CommandClassName: "Notification",
            CommandClass: 0x71,
            Endpoint: null,
            Property: "Access Control",
            PropertyKey: "Door state",
            Value: 22,
            Unit: null,
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: 9);

        var mapped = ZWaveCommandClassMapper.TryMap(envelope);

        Assert.NotNull(mapped);
        Assert.Equal("contact", mapped.FeatureKey);
        Assert.Equal("sensor", mapped.DeviceCategory);
    }

    [Fact]
    public void MapBinarySensor_MapsToMotionFeature()
    {
        var envelope = new ZwaveValueUpdateEnvelope(
            AdapterInstanceId: "test",
            NodeId: 7,
            CommandClassName: "Binary Sensor",
            CommandClass: 0x30,
            Endpoint: null,
            Property: "Motion",
            PropertyKey: null,
            Value: true,
            Unit: null,
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: 10);

        var mapped = ZWaveCommandClassMapper.TryMap(envelope);

        Assert.NotNull(mapped);
        Assert.Equal("binary_motion", mapped.FeatureKey);
        Assert.Equal("sensor", mapped.DeviceCategory);
    }

    [Fact]
    public void MapBattery_Level_MapsToBatteryFeature()
    {
        var envelope = new ZwaveValueUpdateEnvelope(
            AdapterInstanceId: "test",
            NodeId: 8,
            CommandClassName: "Battery",
            CommandClass: 0x80,
            Endpoint: null,
            Property: "level",
            PropertyKey: null,
            Value: 85,
            Unit: "%",
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: 11);

        var mapped = ZWaveCommandClassMapper.TryMap(envelope);

        Assert.NotNull(mapped);
        Assert.Equal("battery", mapped.FeatureKey);
        Assert.Equal(85, mapped.Value);
        Assert.Equal("%", mapped.Unit);
        Assert.Equal("sensor", mapped.DeviceCategory);
    }

    [Fact]
    public void MapDoorLock_MapsToLockStateFeature()
    {
        var envelope = new ZwaveValueUpdateEnvelope(
            AdapterInstanceId: "test",
            NodeId: 9,
            CommandClassName: "Door Lock",
            CommandClass: 0x62,
            Endpoint: null,
            Property: "currentMode",
            PropertyKey: null,
            Value: 255,
            Unit: null,
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: 12);

        var mapped = ZWaveCommandClassMapper.TryMap(envelope);

        Assert.NotNull(mapped);
        Assert.Equal("lock_state", mapped.FeatureKey);
        Assert.Equal(255, mapped.Value);
        Assert.Equal("lock", mapped.DeviceCategory);
    }

    [Fact]
    public void TryMap_UnmappedCommandClass_ReturnsNull()
    {
        var envelope = new ZwaveValueUpdateEnvelope(
            AdapterInstanceId: "test",
            NodeId: 10,
            CommandClassName: "Door Lock Logging",
            CommandClass: 0x4C,
            Endpoint: null,
            Property: "records",
            PropertyKey: null,
            Value: "unknown",
            Unit: null,
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: 13);

        var mapped = ZWaveCommandClassMapper.TryMap(envelope);

        Assert.Null(mapped);
    }

    [Fact]
    public void ClassifyDiscoveredDevice_SwitchMultilevel_CreatesDimmerLight()
    {
        var values = new[]
        {
            new ZwaveNodeValueDescriptor("Switch Multilevel", 0x26, null, "currentValue", null, null, null, false, 50),
            new ZwaveNodeValueDescriptor("Battery", 0x80, null, "level", null, null, "%", false, 85)
        };

        var device = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("test:2", "My Dimmer", values);

        Assert.IsType<DiscoveredLightDevice>(device);
        var light = (DiscoveredLightDevice)device;
        Assert.NotNull(light.Brightness);
        Assert.Equal("brightness", light.Brightness.StateKey);
    }

    [Fact]
    public void ClassifyDiscoveredDevice_DoorLock_CreatesLockDevice()
    {
        var values = new[]
        {
            new ZwaveNodeValueDescriptor("Door Lock", 0x62, null, "targetMode", null, null, null, true, "locked"),
            new ZwaveNodeValueDescriptor("Battery", 0x80, null, "level", null, null, "%", false, 90)
        };

        var device = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("test:9", "Front Door Lock", values);

        Assert.IsType<DiscoveredLockDevice>(device);
        var lockDevice = (DiscoveredLockDevice)device;
        Assert.NotNull(lockDevice.LockState);
        Assert.NotNull(lockDevice.BatteryLevel);
    }

    [Fact]
    public void ClassifyDiscoveredDevice_ThermostatSetpoint_CreatesClimateDevice()
    {
        var values = new[]
        {
            new ZwaveNodeValueDescriptor("Thermostat Setpoint", 0x43, null, "setpoint", "1", null, "°C", true, 21),
            new ZwaveNodeValueDescriptor("Thermostat Mode", 0x40, null, "mode", null, null, null, true, "heat")
        };

        var device = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("test:4", "Living Room Thermostat", values);

        Assert.IsType<DiscoveredClimateDevice>(device);
        var climate = (DiscoveredClimateDevice)device;
        Assert.NotNull(climate.CurrentTemperature);
        Assert.NotNull(climate.TargetTemperature);
        Assert.NotNull(climate.Mode);
    }

    [Fact]
    public void ClassifyDiscoveredDevice_SensorMultilevel_CreatesSensorDevice()
    {
        var values = new[]
        {
            new ZwaveNodeValueDescriptor("Sensor Multilevel", 0x31, null, "Air temperature", "Air temperature", null, "°C", false, 22.5),
            new ZwaveNodeValueDescriptor("Sensor Multilevel", 0x31, null, "Humidity", "Humidity", null, "%", false, 65),
            new ZwaveNodeValueDescriptor("Battery", 0x80, null, "level", null, null, "%", false, 75)
        };

        var device = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("test:5", "Environmental Sensor", values);

        Assert.IsType<DiscoveredSensorDevice>(device);
        var sensor = (DiscoveredSensorDevice)device;
        Assert.NotNull(sensor.Temperature);
        Assert.NotNull(sensor.Humidity);
        Assert.NotNull(sensor.BatteryLevel);
    }

    [Fact]
    public void TryBuildCommand_LockState_BuildsCorrectEnvelope()
    {
        const string adapterInstanceId = "test";
        const int nodeId = 9;
        const string featureKey = "lock_state";
        const string value = "locked";

        var command = ZWaveCommandClassMapper.TryBuildCommand(adapterInstanceId, nodeId, featureKey, value);

        Assert.NotNull(command);
        Assert.Equal(0x62, command.CommandClass);
        Assert.Equal("targetMode", command.Property);
        Assert.Equal("locked", command.Value);
    }

    [Fact]
    public void TryBuildCommand_UnmappedFeatureKey_ReturnsNull()
    {
        const string featureKey = "unknown_feature";

        var command = ZWaveCommandClassMapper.TryBuildCommand("test", 10, featureKey, "value");

        Assert.Null(command);
    }

    private static ZwaveValueUpdateEnvelope MeterEnvelope(string propertyKeyName, object? value) =>
        new("test", 7, "Meter", 0x32, null, "value", PropertyKey: null, Value: value, Unit: null,
            DateTimeOffset.UtcNow, SequenceNumber: 1, PropertyKeyName: propertyKeyName);

    [Fact]
    public void MapMeter_ElectricKwh_MapsToEnergyKeyWithKwhUnit()
    {
        var mapped = ZWaveCommandClassMapper.TryMap(MeterEnvelope("Electric_kWh_Consumed", 0.12));

        Assert.NotNull(mapped);
        Assert.Equal("energy", mapped.FeatureKey);
        Assert.Equal(0.12, mapped.Value);
        Assert.Equal("kWh", mapped.Unit);
        Assert.Equal("sensor", mapped.DeviceCategory);
    }

    [Fact]
    public void MapMeter_ElectricWatts_MapsToPowerKey_SameAsMultilevel()
    {
        var mapped = ZWaveCommandClassMapper.TryMap(MeterEnvelope("Electric_W_Consumed", 1500.0));

        Assert.NotNull(mapped);
        Assert.Equal("power", mapped.FeatureKey);
        Assert.Equal("W", mapped.Unit);
    }

    [Fact]
    public void MapMeter_UnmappedScale_FallsToRawEscapeHatch()
    {
        var mapped = ZWaveCommandClassMapper.TryMap(MeterEnvelope("Electric_kVAh_Consumed", 3.3));

        Assert.NotNull(mapped);
        Assert.NotEqual("energy", mapped.FeatureKey);
        Assert.NotEqual("power", mapped.FeatureKey);
        Assert.StartsWith("meter_", mapped.FeatureKey);
    }

    [Theory]
    [InlineData("Electric_kWh_Consumed", "energy")]
    [InlineData("Electric_W_Consumed", "power")]
    [InlineData("Electric_V_Consumed", "voltage")]
    [InlineData("Electric_A_Consumed", "current")]
    public void CanonicalMeterKeyFor_MappedScales(string scaleName, string expected) =>
        Assert.Equal(expected, ZWaveCommandClassMapper.CanonicalMeterKeyFor(scaleName));

    [Theory]
    [InlineData("Electric_kVAh_Consumed")]
    [InlineData("Electric_PowerFactor")]
    [InlineData("Electric_Pulse_count")]
    [InlineData(null)]
    public void CanonicalMeterKeyFor_UnmappedScales_ReturnNull(string? scaleName) =>
        Assert.Null(ZWaveCommandClassMapper.CanonicalMeterKeyFor(scaleName));

    [Fact]
    public void ClassifyDiscoveredDevice_MeterElectric_CreatesSensorWithEnergyAndPower()
    {
        var values = new[]
        {
            new ZwaveNodeValueDescriptor("Meter", 0x32, null, "value", "65536", "Electric Consumption [kWh]", "kWh", false, 1.5, "Electric_kWh_Consumed"),
            new ZwaveNodeValueDescriptor("Meter", 0x32, null, "value", "66048", "Electric Consumption [W]", "W", false, 800, "Electric_W_Consumed")
        };

        var device = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("test:7", "Whole-Home Meter", values);

        var sensor = Assert.IsType<DiscoveredSensorDevice>(device);
        Assert.NotNull(sensor.Energy);
        Assert.Equal("energy", sensor.Energy.StateKey);
        Assert.Equal("kWh", sensor.Energy.Unit);
        Assert.NotNull(sensor.Power);
        Assert.Equal("power", sensor.Power.StateKey);
    }
}
