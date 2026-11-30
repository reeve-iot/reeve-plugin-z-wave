using System.Globalization;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.ZWave;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class ZWaveMeterStateTests
{
    private static readonly Guid TestId = Guid.NewGuid();

    private static ZwaveValueUpdateEnvelope MeterEnvelope(string propertyKeyName, object? value, string? numericPropertyKey = null) =>
        new(
            AdapterInstanceId: "inst",
            NodeId: 7,
            CommandClassName: "Meter",
            CommandClass: 0x32,
            Endpoint: null,
            Property: "value",
            PropertyKey: numericPropertyKey,
            Value: value,
            Unit: null,
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: 1,
            PropertyKeyName: propertyKeyName);

    private static DiscoveredSensorDevice MeterSensor() =>
        new("inst:7", "Energy Meter", null,
            Power: new DiscoveredNumericFeature("power", "Power", IsControllable: false, Unit: "W"),
            Energy: new DiscoveredNumericFeature("energy", "Energy", IsControllable: false, Unit: "kWh"),
            Voltage: new DiscoveredNumericFeature("voltage", "Voltage", IsControllable: false, Unit: "V"),
            Current: new DiscoveredNumericFeature("current", "Current", IsControllable: false, Unit: "A"));

    private static SensorDevice Parse(DiscoveredSensorDevice discovered, string singleKeyPayload)
    {
        var result = ZWaveStateParser.Parse(
            discovered, TestId, discovered.SourceId, discovered.FriendlyName,
            singleKeyPayload, online: true, lastUpdateUtc: null);
        result.Should().BeOfType<SensorDevice>("a Z-Wave meter state must parse to a SensorDevice");
        return (SensorDevice)result!;
    }

    [Fact]
    public void MapMeter_Kwh_EmitsEnergyKey_WithKwhUnit()
    {
        var mapped = ZWaveCommandClassMapper.TryMap(MeterEnvelope("Electric_kWh_Consumed", 0.12));

        mapped.Should().NotBeNull("a Meter CC kWh value must map");
        mapped!.FeatureKey.Should().Be("energy", "kWh accumulated energy maps to the 'energy' canonical key");
        mapped.Value.Should().Be(0.12, "MapMeter passes the raw vendor value through — conversion happens in the parser");
        mapped.Unit.Should().Be("kWh", "the mapped Unit must be 'kWh' so the parser's EnergyToWattHours scales it");
        mapped.DeviceCategory.Should().Be("sensor");
    }

    [Fact]
    public void MapMeter_Watts_EmitsPowerKey()
    {
        var mapped = ZWaveCommandClassMapper.TryMap(MeterEnvelope("Electric_W_Consumed", 1500.0));

        mapped.Should().NotBeNull();
        mapped!.FeatureKey.Should().Be("power", "instantaneous power via Meter CC maps to the SAME 'power' key as Multilevel");
        mapped.Value.Should().Be(1500.0);
        mapped.Unit.Should().Be("W");
    }

    [Fact]
    public void MapMeter_VoltageAndCurrent_EmitTheirKeys()
    {
        ZWaveCommandClassMapper.TryMap(MeterEnvelope("Electric_V_Consumed", 230.0))!.FeatureKey
            .Should().Be("voltage");
        ZWaveCommandClassMapper.TryMap(MeterEnvelope("Electric_A_Consumed", 6.5))!.FeatureKey
            .Should().Be("current");
    }

    [Fact]
    public void MapMeter_UnmappedScale_FallsToRawEscapeHatch_NotEnergyOrPower()
    {
        var mapped = ZWaveCommandClassMapper.TryMap(MeterEnvelope("Electric_kVAh_Consumed", 3.3));

        mapped.Should().NotBeNull("an unmapped Meter scale still surfaces as a raw diagnostic (never dropped)");
        mapped!.FeatureKey.Should().NotBe("energy", "kVAh is apparent energy, not the canonical energy capability");
        mapped.FeatureKey.Should().NotBe("power");
        mapped.FeatureKey.Should().NotBe("voltage");
        mapped.FeatureKey.Should().NotBe("current");
        mapped.FeatureKey.Should().StartWith("meter_", "unmapped scales use the 'meter_<scale>' raw escape-hatch key");
    }

    [Fact]
    public void Parse_Energy_Kwh012_BecomesWattHours120()
    {
        var result = Parse(MeterSensor(), """{"energy":0.12}""");

        result.Energy.Should().Be(120d,
            "0.12 kWh must surface as 120 watt_hour (×1000 via the SHARED PowerMetricConverters.EnergyToWattHours) — " +
            "the sensor.energy capability is labelled watt_hour, so the stored value must be in watt_hour, not '0.12 Wh'");

        result.Power.Should().BeNull("sparse: only energy was in the payload");
        result.Voltage.Should().BeNull("sparse: only energy was in the payload");
    }

    [Fact]
    public void Parse_Energy_WholeKwh_ScalesExactly()
    {
        var result = Parse(MeterSensor(), """{"energy":5}""");
        result.Energy.Should().Be(5000d, "5 kWh → 5000 watt_hour (×1000)");
    }

    [Fact]
    public void Parse_Power_FromMeter_LandsInPowerField_NoConversion()
    {
        var result = Parse(MeterSensor(), """{"power":1500.5}""");

        result.Power.Should().Be(1500.5d, "Meter CC power (already watts) passes through to the Power field unchanged");
        result.Energy.Should().BeNull("sparse: only power was in the payload");
    }

    [Fact]
    public void Parse_VoltageAndCurrent_FromMeter_PassThrough()
    {
        Parse(MeterSensor(), """{"voltage":230.1}""").Voltage.Should().Be(230.1d, "V passes through");
        Parse(MeterSensor(), """{"current":6.25}""").Current.Should().Be(6.25d, "A passes through");
    }

    [Fact]
    public void EndToEnd_MeterKwhEnvelope_FlowsToCanonicalEnergyWattHours()
    {
        var commaDecimal = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        commaDecimal.NumberFormat.NumberDecimalSeparator = ",";
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = commaDecimal;
        try
        {
            var mapped = ZWaveCommandClassMapper.TryMap(MeterEnvelope("Electric_kWh_Consumed", 2.5));
            mapped.Should().NotBeNull("Meter CC Electric_kWh_Consumed must map to a feature");
            var singleKeyPayload = JsonSerializer.Serialize(
                new Dictionary<string, object?> { [mapped!.FeatureKey] = mapped.Value },
                ZWavePluginJson.Default.IDictionaryStringObject);

            var result = Parse(MeterSensor(), singleKeyPayload);

            result.Energy.Should().Be(2500d,
                "the FeatureKey MapMeter emits ('energy') must match the discovered Energy slot's StateKey so the " +
                "value lands and is scaled 2.5 kWh → 2500 watt_hour");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
