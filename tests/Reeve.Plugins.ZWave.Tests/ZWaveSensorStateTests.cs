using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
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

    private static async Task<SensorDevice> StateAfterAsync(
        IReadOnlyList<ZwaveNodeValueDescriptor> values, params DeviceStateMessage[] reports)
    {
        using var host = new FakePluginHostServices();
        var plugin = new ZWavePlugin(Guid.NewGuid(), new Dictionary<string, string>(), host);
        await plugin.IngestDiscoveredDeviceAsync(TestFrames.Discovered(5, values));
        foreach (var report in reports) await plugin.IngestDeviceStateAsync(report);
        return host.DeviceEventSink.CanonicalStateChanges.Last().State.Should().BeOfType<SensorDevice>().Subject;
    }

    private static ZwaveNodeValueDescriptor Value(string name, int commandClass, string property, string? propertyKey = null, string? unit = null, int endpoint = 0) =>
        new(name, commandClass, endpoint, property, propertyKey, null, unit, false, null, propertyKey);

    private static async Task<SensorDevice> NotifiedAsync(string type, string variable, int code) =>
        await StateAfterAsync([Value("Notification", 0x71, type, variable)], TestFrames.State(5, 0x71, "Notification", type, variable, code));

    [Theory]
    [InlineData(22, true)]
    [InlineData(5632, true)]
    [InlineData(5633, true)]
    [InlineData(23, false)]
    public async Task A_door_state_is_open_or_closed(int code, bool open) =>
        (await NotifiedAsync("Access Control", "Door state", code)).ContactOpen.Should().Be(open);

    [Theory]
    [InlineData(7, true)]
    [InlineData(8, true)]
    [InlineData(0, false)]
    public async Task A_motion_status_is_motion(int code, bool detected) =>
        (await NotifiedAsync("Home Security", "Motion sensor status", code)).MotionDetected.Should().Be(detected);

    [Theory]
    [InlineData("Home Security", "Cover status", 3, nameof(SensorDevice.TamperDetected))]
    [InlineData("Water Alarm", "Sensor status", 2, nameof(SensorDevice.LeakDetected))]
    [InlineData("Home monitoring", "Home occupancy status", 2, nameof(SensorDevice.OccupancyDetected))]
    public async Task A_notification_fills_only_its_own_reading(string type, string variable, int code, string reading)
    {
        var state = await NotifiedAsync(type, variable, code);

        var detected = new Dictionary<string, bool?>
        {
            [nameof(SensorDevice.MotionDetected)] = state.MotionDetected,
            [nameof(SensorDevice.ContactOpen)] = state.ContactOpen,
            [nameof(SensorDevice.TamperDetected)] = state.TamperDetected,
            [nameof(SensorDevice.LeakDetected)] = state.LeakDetected,
            [nameof(SensorDevice.OccupancyDetected)] = state.OccupancyDetected,
        };
        detected.Where(entry => entry.Value is not null).Should().ContainSingle().Which.Should().Be(KeyValuePair.Create(reading, (bool?)true));
    }

    [Fact]
    public async Task A_notification_outranks_the_binary_sensor_for_the_same_reading()
    {
        var state = await StateAfterAsync(
            [Value("Binary Sensor", 0x30, "Motion"), Value("Notification", 0x71, "Home Security", "Motion sensor status")],
            TestFrames.State(5, 0x71, "Notification", "Home Security", "Motion sensor status", 8),
            TestFrames.State(5, 0x30, "Binary Sensor", "Motion", null, false));

        state.MotionDetected.Should().BeTrue();
    }

    [Fact]
    public async Task Formaldehyde_converts_from_moles_to_micrograms()
    {
        const string property = "Formaldehyde (CH₂O) level";

        var state = await StateAfterAsync([Value("Multilevel Sensor", 0x31, property, unit: "mol/m³")],
            TestFrames.State(5, 0x31, "Multilevel Sensor", property, null, 0.000002));

        state.Formaldehyde.Should().BeApproximately(60.05, 0.01);
    }

    [Fact]
    public async Task A_charging_status_does_not_overwrite_the_battery_level()
    {
        var state = await StateAfterAsync(
            [Value("Multilevel Sensor", 0x31, "Air temperature", unit: "°C"), Value("Battery", 0x80, "level")],
            TestFrames.State(5, 0x80, "Battery", "level", null, 64),
            TestFrames.State(5, 0x80, "Battery", "chargingStatus", null, 1),
            TestFrames.State(5, 0x31, "Multilevel Sensor", "Air temperature", null, 20.5));

        state.BatteryLevel.Should().Be(64);
    }

    private static string? Unmapped(SensorDevice state, string key) => state.UnmappedProperties!.Single(property => property.Key == key).CurrentValue;

    [Fact]
    public async Task Each_endpoint_keeps_its_own_temperature()
    {
        const string property = "Air temperature";

        var state = await StateAfterAsync(
            [Value("Multilevel Sensor", 0x31, property, unit: "°C", endpoint: 1), Value("Multilevel Sensor", 0x31, property, unit: "°F", endpoint: 2)],
            TestFrames.State(5, 0x31, "Multilevel Sensor", property, null, 11, endpoint: 1, unit: "°C"),
            TestFrames.State(5, 0x31, "Multilevel Sensor", property, null, 131, endpoint: 2, unit: "°F"));

        state.Temperature.Should().Be(11);
        Unmapped(state, "temperature_ep2").Should().Be("55");
        state.UnmappedProperties!.Single().Unit.Should().Be("°C");
    }

    [Fact]
    public async Task Each_endpoint_keeps_its_own_contact_and_meter()
    {
        var state = await StateAfterAsync(
            [
                Value("Binary Sensor", 0x30, "Door/Window", endpoint: 1), Value("Binary Sensor", 0x30, "Door/Window", endpoint: 2),
                Value("Notification", 0x71, "Home Security", "Motion sensor status", endpoint: 1), Value("Notification", 0x71, "Home Security", "Motion sensor status", endpoint: 2),
                Value("Meter", 0x32, "value", "Electric_W_Consumed", "W"), Value("Meter", 0x32, "value", "Electric_W_Consumed", "W", endpoint: 1),
            ],
            TestFrames.State(5, 0x30, "Binary Sensor", "Door/Window", null, true, endpoint: 1),
            TestFrames.State(5, 0x30, "Binary Sensor", "Door/Window", null, false, endpoint: 2),
            TestFrames.State(5, 0x71, "Notification", "Home Security", "Motion sensor status", 0, endpoint: 1),
            TestFrames.State(5, 0x71, "Notification", "Home Security", "Motion sensor status", 8, endpoint: 2),
            TestFrames.State(5, 0x32, "Meter", "value", "Electric_W_Consumed", 40, endpoint: 0),
            TestFrames.State(5, 0x32, "Meter", "value", "Electric_W_Consumed", 7, endpoint: 1));

        state.Should().BeEquivalentTo(new { ContactOpen = true, MotionDetected = false, Power = 40d });
        bool.Parse(Unmapped(state, "binary_contact_ep2")!).Should().BeFalse();
        bool.Parse(Unmapped(state, "motion_ep2")!).Should().BeTrue();
        Unmapped(state, "power_ep1").Should().Be("7");
    }

    [Fact]
    public async Task Produced_energy_and_power_are_reported_beside_the_consumed_ones()
    {
        var state = await StateAfterAsync(
            [
                Value("Meter", 0x32, "value", "Electric_kWh_Consumed", "kWh"), Value("Meter", 0x32, "value", "Electric_kWh_Produced", "kWh"),
                Value("Meter", 0x32, "value", "Electric_W_Consumed", "W"), Value("Meter", 0x32, "value", "Electric_W_Produced", "W"),
            ],
            TestFrames.State(5, 0x32, "Meter", "value", "Electric_kWh_Consumed", 6),
            TestFrames.State(5, 0x32, "Meter", "value", "Electric_kWh_Produced", 950),
            TestFrames.State(5, 0x32, "Meter", "value", "Electric_W_Consumed", 20),
            TestFrames.State(5, 0x32, "Meter", "value", "Electric_W_Produced", 3000));

        state.Should().BeEquivalentTo(new { Energy = 6000d, Power = 20d });
        Unmapped(state, "energy_produced").Should().Be("950");
        Unmapped(state, "power_produced").Should().Be("3000");
    }

    [Fact]
    public async Task A_sensor_that_changes_its_unit_after_discovery_still_reports_celsius()
    {
        var state = await StateAfterAsync(
            [Value("Multilevel Sensor", 0x31, "Air temperature", unit: "°C")],
            TestFrames.State(5, 0x31, "Multilevel Sensor", "Air temperature", null, 68, unit: "°F"));

        state.Temperature.Should().BeApproximately(20, 1e-9);
    }

    [Fact]
    public async Task A_low_battery_warning_holds_until_the_battery_reports_a_level_again()
    {
        IReadOnlyList<ZwaveNodeValueDescriptor> values = [Value("Notification", 0x71, "Water Alarm", "Sensor status"), Value("Battery", 0x80, "level")];
        var level = TestFrames.State(5, 0x80, "Battery", "level", null, 4);
        var warning = TestFrames.State(5, 0x80, "Battery", "isLow", null, true);

        (await StateAfterAsync(values, level)).BatteryLow.Should().BeFalse();
        (await StateAfterAsync(values, level, warning)).Should().BeEquivalentTo(new { BatteryLevel = 4d, BatteryLow = true });
        (await StateAfterAsync(values, level, warning, level)).BatteryLow.Should().BeFalse();
    }
}
