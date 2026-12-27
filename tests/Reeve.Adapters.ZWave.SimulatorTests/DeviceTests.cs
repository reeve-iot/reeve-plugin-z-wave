using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Adapters.ZWave.SimulatorTests;

[Collection(SimulationCollection.Name)]
public sealed class DeviceTests(ZWaveSimulation simulation)
{
    private const int Smoke = 1;
    private const int CarbonMonoxide = 2;
    private const int Water = 5;
    private const int AccessControl = 6;
    private const int HomeSecurity = 7;
    private const int Gas = 18;
    private const int HomeMonitoring = 22;

    private static string? Unmapped(SensorDevice state, string key) => state.UnmappedProperties!.Single(property => property.Key == key).CurrentValue;

    private Task NotifyAsync(int node, int notificationType, int notificationEvent, object? eventParameters = null) =>
        simulation.Network.ReportAsync(node, "NotificationCCReport",
            new { notificationType, notificationEvent, notificationStatus = 0xff, eventParameters });

    [Fact]
    public async Task A_dimmer_is_a_light_that_reports_its_level()
    {
        var light = await simulation.DiscoveredAsync<DiscoveredLightDevice>(2);
        light.Brightness.Should().NotBeNull();

        await simulation.Network.ReportAsync(2, "MultilevelSwitchCCReport", new { currentValue = 75, targetValue = 75 });

        await simulation.RawStateAsync(2, state => state.Contains("\"brightness\":75", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_colour_bulb_is_a_light_that_reports_its_colour_components()
    {
        var light = await simulation.DiscoveredAsync<DiscoveredLightDevice>(3);
        light.Color.Should().NotBeNull();

        await simulation.Network.ReportAsync(3, "ColorSwitchCCReport", new { colorComponent = 2, currentValue = 200 });

        await simulation.RawStateAsync(3, state =>
            state.Contains("\"color_red\":200", StringComparison.Ordinal) && state.Contains("\"color_green\":20", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_switch_reports_its_state()
    {
        var device = await simulation.DiscoveredAsync<DiscoveredSwitchDevice>(4);
        device.Channels.Should().ContainSingle();

        await simulation.Network.ReportAsync(4, "BinarySwitchCCReport", new { currentValue = true });

        await simulation.StateAsync<SwitchDevice>(4, state => state.Channels is [{ IsOn: true }]);
    }

    [Fact]
    public async Task Each_endpoint_of_a_power_strip_is_a_channel_with_its_own_state()
    {
        var strip = await simulation.DiscoveredAsync<DiscoveredSwitchDevice>(5);
        strip.Channels.Select(channel => channel.Index).Should().Equal(1, 2, 3);
        strip.Channels.Select(channel => channel.Name).Should().Equal("Channel 1", "Channel 2", "Channel 3");

        await simulation.Network.ReportAsync(5, "BinarySwitchCCReport", new { currentValue = true }, endpoint: 3);

        var state = await simulation.StateAsync<SwitchDevice>(5, state => state.Channels.Any(channel => channel is { Index: 3, IsOn: true }));
        state.Channels.Single(channel => channel.Index == 1).IsOn.Should().BeFalse();
    }

    [Fact]
    public async Task A_door_lock_reports_its_bolt_and_battery_and_never_its_user_codes()
    {
        await simulation.DiscoveredAsync<DiscoveredLockDevice>(24);
        await simulation.StateAsync<LockDevice>(24, state => state is { LockState: LockStateTokens.Unlocked, BatteryLevel: 87 });
        const string userCode = "90210317";

        await simulation.Network.ReportAsync(24, "UserCodeCCReport", new { userId = 1, userIdStatus = 1, userCode });
        bool[] handles = [true, true, true, true];
        await simulation.Network.ReportAsync(24, "DoorLockCCOperationReport", new
        {
            currentMode = 0xff, targetMode = 0xff, outsideHandlesCanOpenDoor = handles, insideHandlesCanOpenDoor = handles,
            doorStatus = "closed", boltStatus = "locked", latchStatus = "closed",
        });

        await simulation.StateAsync<LockDevice>(24, state => state is { LockState: LockStateTokens.Locked, BatteryLevel: 87 });
        simulation.Host.Frames.Frames.Should().NotContain(frame => frame.Envelope.Payload.ToString()!.Contains(userCode));
    }

    [Fact]
    public async Task A_celsius_thermostat_reports_its_mode_and_temperatures()
    {
        await simulation.DiscoveredAsync<DiscoveredClimateDevice>(25);

        await simulation.Network.ReportAsync(25, "MultilevelSensorCCReport", new { type = 1, scale = 0, value = 22.5 });
        await simulation.Network.ReportAsync(25, "ThermostatSetpointCCReport", new { type = 2, scale = 0, value = 27 });
        await simulation.Network.ReportAsync(25, "ThermostatModeCCReport", new { mode = 1 });

        await simulation.StateAsync<ClimateDevice>(25, state =>
            state is { CurrentTemperature: 22.5, TargetTemperature: 20, Mode: ClimateModeTokens.Heat });
    }

    [Fact]
    public async Task A_fahrenheit_thermostat_reports_celsius()
    {
        await simulation.DiscoveredAsync<DiscoveredClimateDevice>(26);

        await simulation.StateAsync<ClimateDevice>(26, state => state.TargetTemperature is > 19.9 and < 20.1);
    }

    [Fact]
    public async Task A_multisensor_reports_every_mapped_reading()
    {
        var sensor = await simulation.DiscoveredAsync<DiscoveredSensorDevice>(9);
        sensor.Temperature.Should().NotBeNull();

        await simulation.Network.ReportAsync(9, "MultilevelSensorCCReport", new { type = 5, scale = 0, value = 51 });

        var state = await simulation.StateAsync<SensorDevice>(9, state => state.Humidity == 51);
        state.Should().BeEquivalentTo(new
        {
            Temperature = 21.5, Illuminance = 320d, Power = 12.5, Voltage = 230.1, Current = 0.05, Co2 = 612d, UvIndex = 3d, Noise = 41d,
            Pm1 = 4d, Pm25 = 7d, Pm10 = 11d, SoilMoisture = 33d,
        });
        state.Formaldehyde.Should().BeApproximately(30.03, 0.01);
    }

    [Fact]
    public async Task A_motion_sensor_reports_motion_and_tampering()
    {
        var sensor = await simulation.DiscoveredAsync<DiscoveredSensorDevice>(10);
        sensor.FriendlyName.Should().Be("ZW100");
        sensor.MotionDetected.Should().NotBeNull();
        sensor.TamperDetected.Should().NotBeNull();

        await NotifyAsync(10, HomeSecurity, 8);
        await simulation.StateAsync<SensorDevice>(10, state => state is { MotionDetected: true, TamperDetected: false, BatteryLevel: 87 });

        await NotifyAsync(10, HomeSecurity, 3);
        await simulation.StateAsync<SensorDevice>(10, state => state is { MotionDetected: true, TamperDetected: true });

        await NotifyAsync(10, HomeSecurity, 0);
        await simulation.StateAsync<SensorDevice>(10, state => state is { MotionDetected: false, TamperDetected: false });
    }

    [Fact]
    public async Task A_door_sensor_reports_open_and_closed()
    {
        var sensor = await simulation.DiscoveredAsync<DiscoveredSensorDevice>(11);
        sensor.ContactOpen.Should().NotBeNull();

        await NotifyAsync(11, AccessControl, 22);
        await simulation.StateAsync<SensorDevice>(11, state => state.ContactOpen == true);

        await NotifyAsync(11, AccessControl, 23);
        await simulation.StateAsync<SensorDevice>(11, state => state.ContactOpen == false);
    }

    [Fact]
    public async Task A_leak_sensor_reports_water()
    {
        var sensor = await simulation.DiscoveredAsync<DiscoveredSensorDevice>(12);
        sensor.LeakDetected.Should().NotBeNull();

        await NotifyAsync(12, Water, 2);
        await simulation.StateAsync<SensorDevice>(12, state => state.LeakDetected == true);
    }

    [Fact]
    public async Task A_smoke_and_carbon_monoxide_detector_reports_each_alarm_and_its_maintenance()
    {
        var detector = await simulation.DiscoveredAsync<DiscoveredSmokeCoDetectorDevice>(13);
        detector.Smoke.Should().NotBeNull();
        detector.CarbonMonoxide.Should().NotBeNull();
        await simulation.StateAsync<SmokeCoDetectorDevice>(13, state =>
            state is { SmokeDetected: false, CoDetected: false, AlarmState: AlarmStateTokens.Normal, BatteryLevel: 87 });

        await NotifyAsync(13, Smoke, 2);
        await simulation.StateAsync<SmokeCoDetectorDevice>(13, state =>
            state is { SmokeDetected: true, CoDetected: false, AlarmState: AlarmStateTokens.Critical });

        await NotifyAsync(13, Smoke, 5);
        await simulation.StateAsync<SmokeCoDetectorDevice>(13, state =>
            state is { SmokeDetected: true, EndOfLife: true, AlarmState: AlarmStateTokens.Critical });

        await NotifyAsync(13, Smoke, 0);
        await NotifyAsync(13, CarbonMonoxide, 2);
        await simulation.StateAsync<SmokeCoDetectorDevice>(13, state =>
            state is { SmokeDetected: false, CoDetected: true, AlarmState: AlarmStateTokens.Critical });
    }

    [Theory]
    [InlineData(1, false, AlarmStateTokens.Normal)]
    [InlineData(2, true, AlarmStateTokens.Warning)]
    public async Task The_result_of_a_carbon_monoxide_test_is_a_fault_only_when_it_failed(int result, bool fault, string alarmState)
    {
        await simulation.DiscoveredAsync<DiscoveredSmokeCoDetectorDevice>(13);
        await NotifyAsync(13, Smoke, 0);
        await NotifyAsync(13, CarbonMonoxide, 0);

        await NotifyAsync(13, CarbonMonoxide, 3, new[] { result });

        await simulation.StateAsync<SmokeCoDetectorDevice>(13, state => state.FaultDetected == fault && state.AlarmState == alarmState);
        await NotifyAsync(13, CarbonMonoxide, 3, new[] { 1 });
    }

    [Fact]
    public async Task A_gas_detector_reports_gas()
    {
        var detector = await simulation.DiscoveredAsync<DiscoveredGasDetectorDevice>(14);
        detector.GasDetected.Should().NotBeNull();

        await NotifyAsync(14, Gas, 2);
        await simulation.StateAsync<GasDetectorDevice>(14, state => state is { GasDetected: true, AlarmState: AlarmStateTokens.Critical });
    }

    [Fact]
    public async Task An_occupancy_sensor_reports_occupancy()
    {
        await simulation.DiscoveredAsync<DiscoveredSensorDevice>(15);

        await NotifyAsync(15, HomeMonitoring, 2);

        await simulation.StateAsync<SensorDevice>(15, state => state.OccupancyDetected == true);
    }

    [Fact]
    public async Task A_binary_sensor_reports_each_of_its_sensor_types_separately()
    {
        await simulation.DiscoveredAsync<DiscoveredSensorDevice>(16);
        await simulation.Network.ReportAsync(16, "BinarySensorCCReport", new { type = 12, value = false });

        await simulation.Network.ReportAsync(16, "BinarySensorCCReport", new { type = 10, value = true });
        await simulation.StateAsync<SensorDevice>(16, state =>
            state is { ContactOpen: true, LeakDetected: false, TamperDetected: false, MotionDetected: false });

        await simulation.Network.ReportAsync(16, "BinarySensorCCReport", new { type = 6, value = true });
        await simulation.StateAsync<SensorDevice>(16, state => state is { ContactOpen: true, LeakDetected: true, MotionDetected: false });
    }

    [Fact]
    public async Task An_energy_meter_reports_watt_hours()
    {
        await simulation.DiscoveredAsync<DiscoveredSensorDevice>(17);

        await simulation.StateAsync<SensorDevice>(17, state => state is { Energy: 120, Power: 35, Voltage: 229.5, Current: 0.15 });
    }

    [Fact]
    public async Task A_bidirectional_meter_keeps_produced_apart_from_consumed_energy()
    {
        await simulation.DiscoveredAsync<DiscoveredSensorDevice>(21);

        await simulation.StateAsync<SensorDevice>(21, state => state is { Energy: 120, Power: 35 }
            && Unmapped(state, "energy_produced") == "0.95" && Unmapped(state, "power_produced") == "3000");
    }

    [Fact]
    public async Task Each_endpoint_of_a_sensor_keeps_its_own_temperature()
    {
        await simulation.DiscoveredAsync<DiscoveredSensorDevice>(22);

        await simulation.Network.ReportAsync(22, "MultilevelSensorCCReport", new { type = 1, scale = 0, value = 11 }, endpoint: 1);
        await simulation.Network.ReportAsync(22, "MultilevelSensorCCReport", new { type = 1, scale = 0, value = 55 }, endpoint: 2);

        await simulation.StateAsync<SensorDevice>(22, state => state.Temperature == 11 && Unmapped(state, "temperature_ep2") == "55");
    }

    [Fact]
    public async Task A_sensor_that_switches_to_fahrenheit_still_reports_celsius()
    {
        await simulation.StateAsync<SensorDevice>(23, state => state.Temperature == 21.5);

        await simulation.Network.ReportAsync(23, "MultilevelSensorCCReport", new { type = 1, scale = 1, value = 68 });

        await simulation.StateAsync<SensorDevice>(23, state => state.Temperature is > 19.9 and < 20.1);
    }

    [Fact]
    public async Task A_low_battery_warning_is_reported()
    {
        await simulation.DiscoveredAsync<DiscoveredSensorDevice>(11);

        await simulation.Network.ReportAsync(11, "BatteryCCReport", new { level = 255 });

        await simulation.StateAsync<SensorDevice>(11, state => state.BatteryLow == true);
    }

    [Fact]
    public void The_controller_is_not_a_device() => simulation.Discovered(1).Should().BeNull();

    [Theory]
    [InlineData(18, 1, 0, DeviceEventTypeTokens.ButtonSingleClick)]
    [InlineData(18, 2, 3, DeviceEventTypeTokens.ButtonDoubleClick)]
    [InlineData(18, 3, 4, DeviceEventTypeTokens.ButtonTripleClick)]
    [InlineData(18, 4, 2, DeviceEventTypeTokens.ButtonHold)]
    [InlineData(18, 4, 1, DeviceEventTypeTokens.ButtonRelease)]
    [InlineData(2, 1, 0, DeviceEventTypeTokens.ButtonSingleClick)]
    public async Task A_scene_button_press_is_a_device_event(int node, int sceneNumber, int keyAttribute, string eventType)
    {
        await simulation.Network.ReportAsync(node, "CentralSceneCCNotification",
            new { sequenceNumber = sceneNumber * 10 + keyAttribute, sceneNumber, keyAttribute, slowRefresh = false });

        await simulation.DeviceEventAsync(node, occurred => occurred.EventType == eventType && occurred.Payload.ButtonIndex == sceneNumber);
    }

    [Fact]
    public async Task A_scene_controller_lists_its_scenes()
    {
        var controller = await simulation.DiscoveredAsync<DiscoveredSceneControllerDevice>(18);

        controller.AvailableEventTypes.Should().Equal("001", "002", "003", "004");
    }

    [Fact]
    public async Task Values_without_a_mapping_never_replace_the_state_of_a_typed_device()
    {
        await simulation.StateAsync<LockDevice>(6, _ => true);
        await simulation.StateAsync<SensorDevice>(17, _ => true);

        simulation.Host.Services.DeviceEventSink.StateChanges
            .Where(change => change.StateJson.Contains("rawCommandClass", StringComparison.Ordinal))
            .Select(change => simulation.Discovered(int.Parse(change.DeviceSourceId.Split(':')[1])))
            .Should().AllBeOfType<DiscoveredUnknownDevice>();
    }

    [Fact]
    public async Task A_node_without_a_mapped_command_class_is_an_unknown_device_with_raw_values()
    {
        await simulation.DiscoveredAsync<DiscoveredUnknownDevice>(19);

        await simulation.RawStateAsync(19, state => state.Contains("Sound Switch", StringComparison.Ordinal));
    }
}
