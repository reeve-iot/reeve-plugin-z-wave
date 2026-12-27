using AwesomeAssertions;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.PluginAbstractions;
using Reeve.Plugins.ZWave;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class ZWaveMeterDescriptorTests
{
    private static ZwaveNodeValueDescriptor Meter(string propertyKeyName, string? unit = null, string? numericPropertyKey = null) =>
        new("Meter", 0x32, Endpoint: null,
            Property: "value",
            PropertyKey: numericPropertyKey,
            Label: $"Electric Consumption [{unit ?? "?"}]",
            Unit: unit,
            Writable: false,
            CurrentValue: null,
            PropertyKeyName: propertyKeyName);

    private static ZwaveNodeValueDescriptor Multilevel(string sensorTypeLabel, string? unit = null) =>
        new("Sensor Multilevel", 0x31, Endpoint: null,
            Property: "value",
            PropertyKey: sensorTypeLabel,
            Label: sensorTypeLabel,
            Unit: unit,
            Writable: false,
            CurrentValue: null);

    private static DiscoveredSensorDevice Classify(params ZwaveNodeValueDescriptor[] values)
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("inst:77", "Energy Meter", values);
        discovered.Should().BeOfType<DiscoveredSensorDevice>("a node with a Meter CC classifies as a sensor");
        return (DiscoveredSensorDevice)discovered;
    }

    [Fact]
    public void MeterKwh_FillsEnergySlot_WithKwhUnit_ReadOnly()
    {
        var sensor = Classify(Meter("Electric_kWh_Consumed", "kWh", numericPropertyKey: "65536"));

        sensor.Energy.Should().NotBeNull("a Meter CC kWh scale must fill the Energy slot");
        sensor.Energy!.StateKey.Should().Be("energy", "Energy slot StateKey must be 'energy' (matches MapMeter's FeatureKey)");
        sensor.Energy.IsControllable.Should().BeFalse("Energy is read-only");
        sensor.Energy.Unit.Should().Be("kWh",
            "the Energy slot must declare the vendor unit 'kWh' so the state parser's EnergyToWattHours scales kWh→watt_hour");

        sensor.Power.Should().BeNull("a pure kWh meter has no Power scale → Power slot stays null (kWh must NOT match 'W')");
        sensor.Voltage.Should().BeNull("kWh must not bleed into Voltage");
        sensor.Current.Should().BeNull("kWh must not bleed into Current");
    }

    [Fact]
    public void MeterWatts_FillsPowerSlot_SameKeyAsMultilevel_ReadOnly()
    {
        var sensor = Classify(Meter("Electric_W_Consumed", "W", numericPropertyKey: "66048"));

        sensor.Power.Should().NotBeNull("a Meter CC W scale must fill the Power slot (devices may report power on Meter, not Multilevel)");
        sensor.Power!.StateKey.Should().Be("power", "Power via Meter CC lands on the SAME 'power' key the Multilevel path uses");
        sensor.Power.IsControllable.Should().BeFalse("Power is read-only");
        sensor.Power.Unit.Should().Be("W");

        sensor.Energy.Should().BeNull("a pure W meter has no kWh scale → Energy slot stays null");
    }

    [Fact]
    public void MeterVoltageAndCurrent_FillTheirSlots_ReadOnly()
    {
        var sensor = Classify(
            Meter("Electric_V_Consumed", "V"),
            Meter("Electric_A_Consumed", "A"));

        sensor.Voltage.Should().NotBeNull("a Meter CC V scale must fill the Voltage slot");
        sensor.Voltage!.StateKey.Should().Be("voltage");
        sensor.Voltage.IsControllable.Should().BeFalse("Voltage is read-only");

        sensor.Current.Should().NotBeNull("a Meter CC A scale must fill the Current slot");
        sensor.Current!.StateKey.Should().Be("current");
        sensor.Current.IsControllable.Should().BeFalse("Current is read-only");
    }

    [Fact]
    public void MeterElectric_FullSet_AllFourMappedScales_LandIndependently()
    {
        var sensor = Classify(
            Meter("Electric_kWh_Consumed", "kWh"),
            Meter("Electric_W_Consumed", "W"),
            Meter("Electric_V_Consumed", "V"),
            Meter("Electric_A_Consumed", "A"));

        sensor.Energy.Should().NotBeNull("kWh → Energy");
        sensor.Power.Should().NotBeNull("W → Power");
        sensor.Voltage.Should().NotBeNull("V → Voltage");
        sensor.Current.Should().NotBeNull("A → Current");

        sensor.Energy!.StateKey.Should().Be("energy");
        sensor.Power!.StateKey.Should().Be("power");
        sensor.Voltage!.StateKey.Should().Be("voltage");
        sensor.Current!.StateKey.Should().Be("current");
    }

    [Fact]
    public void PowerOnBothCcs_FillsSinglePowerSlot_NoDoubleEmit()
    {
        var sensor = Classify(
            Multilevel("Power", "W"),
            Meter("Electric_W_Consumed", "W"));

        sensor.Power.Should().NotBeNull("the node reports power on both CCs → the single Power slot is filled");
        sensor.Power!.StateKey.Should().Be("power",
            "both CCs map to the one canonical 'power' key — there is exactly one Power slot, never two");
    }

    [Fact]
    public void EnergyFromMeter_CoexistsWith_PowerFromMultilevel()
    {
        var sensor = Classify(
            Multilevel("Power", "W"),
            Meter("Electric_kWh_Consumed", "kWh"));

        sensor.Power.Should().NotBeNull("Multilevel supplies instantaneous Power");
        sensor.Power!.StateKey.Should().Be("power");
        sensor.Energy.Should().NotBeNull("Meter CC supplies accumulated Energy (kWh) — Multilevel never does");
        sensor.Energy!.StateKey.Should().Be("energy");
        sensor.Energy.Unit.Should().Be("kWh");
    }

    [Theory]
    [InlineData("Electric_kVAh_Consumed", "kVAh")]
    [InlineData("Electric_kVar_Consumed", "kVar")]
    [InlineData("Electric_PowerFactor", "Power Factor")]
    [InlineData("Electric_Pulse_count", "")]
    public void UnmappedMeterScales_FillNoCanonicalSlot(string propertyKeyName, string unit)
    {
        var sensor = Classify(Meter(propertyKeyName, string.IsNullOrEmpty(unit) ? null : unit));

        sensor.Energy.Should().BeNull($"'{propertyKeyName}' has no canonical energy capability");
        sensor.Power.Should().BeNull($"'{propertyKeyName}' must not be mis-mapped to Power");
        sensor.Voltage.Should().BeNull($"'{propertyKeyName}' must not leak into Voltage (substring-trap guard)");
        sensor.Current.Should().BeNull($"'{propertyKeyName}' must not leak into Current (substring-trap guard)");
    }

    [Fact]
    public void MixedNode_MappedScalesLand_UnmappedScalesDropped()
    {
        var sensor = Classify(
            Meter("Electric_kWh_Consumed", "kWh"),
            Meter("Electric_W_Consumed", "W"),
            Meter("Electric_kVAh_Consumed", "kVAh"),
            Meter("Electric_PowerFactor", "Power Factor"));

        sensor.Energy.Should().NotBeNull("kWh maps to Energy");
        sensor.Power.Should().NotBeNull("W maps to Power");
        sensor.Voltage.Should().BeNull("no V scale present; kVAh must not fabricate Voltage");
        sensor.Current.Should().BeNull("no A scale present; kVAh must not fabricate Current");
    }

    [Theory]
    [InlineData("Electric_kWh_Consumed", "energy")]
    [InlineData("Electric_kWh_Produced", "energy_produced")]
    [InlineData("Electric_W_Produced", "power_produced")]
    [InlineData("kWh", "energy")]
    [InlineData("Electric_W_Consumed", "power")]
    [InlineData("W", "power")]
    [InlineData("Electric_V_Consumed", "voltage")]
    [InlineData("V", "voltage")]
    [InlineData("Electric_A_Consumed", "current")]
    [InlineData("A", "current")]
    public void CanonicalMeterKeyFor_MappedScales_ReturnExpectedKey(string scaleName, string expectedKey)
    {
        ZWaveCommandClassMapper.CanonicalMeterKeyFor(scaleName)
            .Should().Be(expectedKey, $"'{scaleName}' should map to canonical key '{expectedKey}'");
    }

    [Theory]
    [InlineData("Electric_kVAh_Consumed")]
    [InlineData("kVAh")]
    [InlineData("Electric_kVar_Consumed")]
    [InlineData("Electric_kVarh_Consumed")]
    [InlineData("Electric_PowerFactor")]
    [InlineData("Power Factor")]
    [InlineData("Electric_Pulse_count")]
    [InlineData("")]
    [InlineData(null)]
    public void CanonicalMeterKeyFor_UnmappedOrAbsentScales_ReturnNull(string? scaleName)
    {
        ZWaveCommandClassMapper.CanonicalMeterKeyFor(scaleName)
            .Should().BeNull($"'{scaleName ?? "<null>"}' must not map to any canonical key (escape hatch)");
    }
}
