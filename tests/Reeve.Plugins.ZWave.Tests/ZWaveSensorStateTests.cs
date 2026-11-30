using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.ZWave;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class ZWaveSensorStateTests
{
    private static readonly Guid TestId = Guid.NewGuid();

    private static DiscoveredSensorDevice SensorWithCo2() =>
        new("inst:1", "CO2 Sensor", null,
            Co2: new DiscoveredNumericFeature("co2", "Carbon Dioxide", IsControllable: false, Unit: "ppm"));

    private static DiscoveredSensorDevice SensorWithPower() =>
        new("inst:1", "Power Meter", null,
            Power: new DiscoveredNumericFeature("power", "Power", IsControllable: false, Unit: "W"),
            Voltage: new DiscoveredNumericFeature("voltage", "Voltage", IsControllable: false, Unit: "V"),
            Current: new DiscoveredNumericFeature("current", "Current", IsControllable: false, Unit: "A"));

    private static DiscoveredSensorDevice SensorWithAllPm() =>
        new("inst:1", "Air Quality Sensor", null,
            Pm1: new DiscoveredNumericFeature("pm1", "PM1", IsControllable: false, Unit: "µg/m³"),
            Pm25: new DiscoveredNumericFeature("pm25", "PM2.5", IsControllable: false, Unit: "µg/m³"),
            Pm10: new DiscoveredNumericFeature("pm10", "PM10", IsControllable: false, Unit: "µg/m³"));

    private static DiscoveredSensorDevice SensorWithNotifications() =>
        new("inst:1", "Security Sensor", null,
            MotionDetected: new DiscoveredToggleFeature("motion", "Motion Detected", IsControllable: false),
            OccupancyDetected: new DiscoveredToggleFeature("occupancy", "Occupancy Detected", IsControllable: false),
            LeakDetected: new DiscoveredToggleFeature("leak", "Leak Detected", IsControllable: false),
            TamperDetected: new DiscoveredToggleFeature("tamper", "Tamper Detected", IsControllable: false));

    private static SensorDevice Parse(DiscoveredSensorDevice discovered, string singleKeyPayload)
    {
        var result = ZWaveStateParser.Parse(
            discovered,
            TestId,
            discovered.SourceId,
            discovered.FriendlyName,
            singleKeyPayload,
            online: true,
            lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>("Z-Wave sensor state must parse to a SensorDevice");
        return (SensorDevice)result!;
    }

    [Fact]
    public void Co2_Value800_LandsInCo2Field()
    {
        var result = Parse(SensorWithCo2(), """{"co2":800}""");

        result.Co2.Should().Be(800d, "CO₂ reading 800 ppm must land in the Co2 field");

        result.Temperature.Should().BeNull("sparse: only co2 was in the payload");
        result.Power.Should().BeNull("sparse: only co2 was in the payload");
    }

    [Fact]
    public void Power_Value1250_LandsInPowerField()
    {
        var result = Parse(SensorWithPower(), """{"power":1250.5}""");

        result.Power.Should().Be(1250.5d, "Power reading 1250.5 W must land in the Power field");
        result.Energy.Should().BeNull("Energy is not produced — null even when Power is present");
        result.Voltage.Should().BeNull("sparse: only power was in the payload");
    }

    [Fact]
    public void Energy_IsAlwaysNull_RegardlessOfPayload()
    {
        var result = Parse(SensorWithPower(), """{"power":500}""");

        result.Energy.Should().BeNull("Energy is not produced (Meter CC path, not Multilevel Sensor) — always null");
    }

    [Fact]
    public void Power_Voltage_Current_AllReadCorrectly()
    {
        var voltageResult = Parse(SensorWithPower(), """{"voltage":230.1}""");
        voltageResult.Voltage.Should().Be(230.1d, "Voltage reading 230.1 V must land in the Voltage field");
        voltageResult.Power.Should().BeNull("sparse: only voltage was in the payload");

        var currentResult = Parse(SensorWithPower(), """{"current":2.5}""");
        currentResult.Current.Should().Be(2.5d, "Current reading 2.5 A must land in the Current field");
    }

    [Fact]
    public void WaterAlarm_TrueValue_LandsInLeakDetected()
    {
        var result = Parse(SensorWithNotifications(), """{"leak":true}""");

        result.LeakDetected.Should().Be(true, "'leak' payload value must land in LeakDetected");
        result.MotionDetected.Should().BeNull("sparse: leak payload must not bleed to MotionDetected");
    }

    [Fact]
    public void Occupancy_TrueValue_LandsInOccupancyDetected_NotMotion()
    {
        var result = Parse(SensorWithNotifications(), """{"occupancy":true}""");

        result.OccupancyDetected.Should().Be(true, "'occupancy' payload must land in OccupancyDetected");
        result.MotionDetected.Should().BeNull("occupancy must NOT populate MotionDetected (separate slots)");
    }

    [Fact]
    public void Motion_TrueValue_LandsInMotionDetected_NotOccupancy()
    {
        var result = Parse(SensorWithNotifications(), """{"motion":true}""");

        result.MotionDetected.Should().Be(true, "'motion' payload must land in MotionDetected");
        result.OccupancyDetected.Should().BeNull("motion must NOT populate OccupancyDetected (separate slots)");
    }

    [Fact]
    public void Tamper_TrueValue_LandsInTamperDetected()
    {
        var result = Parse(SensorWithNotifications(), """{"tamper":true}""");

        result.TamperDetected.Should().Be(true, "'tamper' payload must land in TamperDetected");
    }

    [Fact]
    public void Pm25_Payload_LandsInPm25_NotPm1_NotPm10()
    {
        var result = Parse(SensorWithAllPm(), """{"pm25":35.2}""");

        result.Pm25.Should().Be(35.2d, "PM2.5 value must land in the Pm25 field");
        result.Pm1.Should().BeNull("PM2.5 payload must NOT populate Pm1");
        result.Pm10.Should().BeNull("PM2.5 payload must NOT populate Pm10");
    }

    [Fact]
    public void Pm10_Payload_LandsInPm10_NotPm1()
    {
        var result = Parse(SensorWithAllPm(), """{"pm10":12.0}""");

        result.Pm10.Should().Be(12.0d, "PM10 value must land in the Pm10 field");
        result.Pm1.Should().BeNull("PM10 payload must NOT populate Pm1 (the PM1 reading is a substring of PM10)");
        result.Pm25.Should().BeNull("PM10 payload must NOT populate Pm25");
    }

    [Fact]
    public void Pm1_Payload_LandsInPm1_Only()
    {
        var result = Parse(SensorWithAllPm(), """{"pm1":5.0}""");

        result.Pm1.Should().Be(5.0d, "PM1 value must land in the Pm1 field");
        result.Pm10.Should().BeNull("PM1 payload must NOT populate Pm10");
        result.Pm25.Should().BeNull("PM1 payload must NOT populate Pm25");
    }

    [Theory]
    [InlineData("Carbon dioxide (CO₂) level", "co2")]
    [InlineData("Carbon dioxide level", "co2")]
    [InlineData("carbon dioxide", "co2")]
    [InlineData("Power", "power")]
    [InlineData("power", "power")]
    [InlineData("Voltage", "voltage")]
    [InlineData("Current", "current")]
    [InlineData("ultraviolet", "ultraviolet")]
    [InlineData("Loudness", "loudness")]
    [InlineData("Volatile Organic Compound level", "voc")]
    [InlineData("Formaldehyde level", "formaldehyde")]
    [InlineData("Particulate Matter 2.5", "pm25")]
    [InlineData("Particulate Matter 10", "pm10")]
    [InlineData("Particulate Matter 1", "pm1")]
    [InlineData("Soil humidity", "soil_moisture")]
    [InlineData("Soil moisture", "soil_moisture")]
    [InlineData("Air temperature", "temperature")]
    [InlineData("Humidity", "humidity")]
    [InlineData("Illuminance", "illuminance")]
    public void CanonicalSensorKeyFor_KnownLabels_ReturnCorrectKey(string input, string expectedKey)
    {
        var actual = ZWaveCommandClassMapper.CanonicalSensorKeyFor(input);
        actual.Should().Be(expectedKey, $"'{input}' should map to canonical key '{expectedKey}'");
    }

    [Theory]
    [InlineData("Soil temperature")]
    [InlineData("Soil salinity")]
    [InlineData("Soil reactivity")]
    [InlineData("Electric Current")]
    [InlineData("Air Quality Index")]
    [InlineData("something unknown")]
    public void CanonicalSensorKeyFor_UnknownOrBuggyLabels_ReturnNull(string input)
    {
        var actual = ZWaveCommandClassMapper.CanonicalSensorKeyFor(input);
        actual.Should().BeNull($"'{input}' must not map to any canonical sensor key");
    }

    [Theory]
    [InlineData("door/window", "contact")]
    [InlineData("motion detection", "motion")]
    [InlineData("motion", "motion")]
    [InlineData("water alarm", "leak")]
    [InlineData("occupancy detected", "occupancy")]
    [InlineData("occupancy", "occupancy")]
    [InlineData("tampering detected", "tamper")]
    [InlineData("tamper", "tamper")]
    [InlineData("vibration detected", "vibration")]
    [InlineData("glass breakage detected", "vibration")]
    public void CanonicalNotificationKeyFor_KnownTypes_ReturnCorrectKey(string input, string expectedKey)
    {
        var actual = ZWaveCommandClassMapper.CanonicalNotificationKeyFor(input);
        actual.Should().Be(expectedKey, $"notification type '{input}' should map to canonical key '{expectedKey}'");
    }

    [Theory]
    [InlineData("smoke alarm")]
    [InlineData("smoke")]
    [InlineData("carbon monoxide")]
    [InlineData("gas alarm")]
    [InlineData("gas leak")]
    [InlineData("combustible gas detected")]
    public void CanonicalNotificationKeyFor_DetectorTypes_ReturnNull(string input)
    {
        var actual = ZWaveCommandClassMapper.CanonicalNotificationKeyFor(input);
        actual.Should().BeNull($"detector notification type '{input}' must return null (a dedicated safety type owns it)");
    }
}
