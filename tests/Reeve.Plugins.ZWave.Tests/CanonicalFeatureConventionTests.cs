using AwesomeAssertions;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class CanonicalFeatureConventionTests
{
    [Fact]
    public void SwitchMultilevel_BrightnessFeatureKey_MatchesCanonicalDimmerKey()
    {
        var values = new[]
        {
            new ZwaveNodeValueDescriptor(
                "Switch Multilevel", 0x26, null, "currentValue", null, "Dim level", "%", false, 50)
        };

        var device = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("inst:2", "Dimmer", values);

        device.Should().BeOfType<DiscoveredLightDevice>();
        var light = (DiscoveredLightDevice)device;
        light.Brightness.Should().NotBeNull();
        light.Brightness!.StateKey.Should().Be("brightness",
            "Z-Wave brightness must use the same state key as every Reeve plugin so the feature projection is identical across plugins");
        light.Brightness.IsControllable.Should().BeFalse(
            "lights have no command path, so they are not advertised as controllable");
        light.Brightness.Unit.Should().BeNull(
            "the brightness range is in canonical units and carries no unit; the catalog supplies 'percent'");
        light.Brightness.MaxValue.Should().Be(100d,
            "Z-Wave's 0..99 vendor scale (99=100%) is converted to canonical percent 0–100, matching the canonical range");

        light.State.Should().NotBeNull();
        light.State.StateKey.Should().Be("state",
            "on/off state key must match the canonical convention");
        light.State.IsControllable.Should().BeFalse();
    }

    [Fact]
    public void SensorMultilevel_Temperature_StateKey_MatchesCanonicalSensorKey()
    {
        var values = new[]
        {
            new ZwaveNodeValueDescriptor(
                "Sensor Multilevel", 0x31, null, "Air temperature", "Air temperature", "Temperature", "°C", false, 21.5)
        };

        var device = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("inst:5", "Temp Sensor", values);

        device.Should().BeOfType<DiscoveredSensorDevice>();
        var sensor = (DiscoveredSensorDevice)device;
        sensor.Temperature.Should().NotBeNull();
        sensor.Temperature!.StateKey.Should().Be("temperature",
            "temperature feature key must match the canonical convention");
        sensor.Temperature.Unit.Should().Be("°C",
            "temperature unit must match the canonical convention");
        sensor.Temperature.IsControllable.Should().BeFalse(
            "temperature is a read-only sensor feature");
    }

    [Fact]
    public void ClassifyDiscoveredDevice_SwitchMultilevel_ProducesExactBrightnessShape()
    {
        var values = new[]
        {
            new ZwaveNodeValueDescriptor("Switch Multilevel", 0x26, null, "currentValue", null, null, "%", false, 75)
        };

        var device = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("inst:3", "Kitchen Lamp", values);

        device.Should().BeEquivalentTo(new DiscoveredLightDevice(
            SourceId: "inst:3",
            FriendlyName: "Kitchen Lamp",
            SourceTopic: null,
            State: new DiscoveredToggleFeature("state", "State", IsControllable: false),
            Brightness: new DiscoveredNumericFeature(
                "brightness", "Brightness",
                IsControllable: false,
                MinValue: 0, MaxValue: 100, Step: null, Unit: null),
            ColorTemperature: null,
            Color: null),
            "the dimmer shape is the canonical dimmer shape (percent range)");
    }

    [Fact]
    public void TryMap_SwitchMultilevel_BrightnessValue_MatchesCanonicalFeatureKey()
    {
        var envelope = new ZwaveValueUpdateEnvelope(
            AdapterInstanceId: "inst",
            NodeId: 2,
            CommandClassName: "Switch Multilevel",
            CommandClass: 0x26,
            Endpoint: null,
            Property: "currentValue",
            PropertyKey: null,
            Value: 75,
            Unit: "%",
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: 1);

        var mapped = ZWaveCommandClassMapper.TryMap(envelope);

        mapped.Should().NotBeNull();
        mapped!.FeatureKey.Should().Be("brightness");
        mapped.Value.Should().Be(75);
        mapped.Unit.Should().Be("%");
    }
}
