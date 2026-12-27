using AwesomeAssertions;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class ZWaveDetectorStateTests : IDisposable
{
    private const int Node = 42;

    private readonly FakePluginHostServices _host = new();
    private readonly ZWavePlugin _plugin;

    public ZWaveDetectorStateTests() => _plugin = new ZWavePlugin(Guid.NewGuid(), new Dictionary<string, string>(), _host);

    public void Dispose() => _host.Dispose();

    private Task<TState> StateAfterAsync<TState>(params (string Type, string Variable, int Code)[] reports) where TState : CanonicalDevice =>
        StateAfterEndpointReportsAsync<TState>([.. reports.Select(report => (0, report.Type, report.Variable, report.Code))]);

    private async Task<TState> StateAfterEndpointReportsAsync<TState>(params (int Endpoint, string Type, string Variable, int Code)[] reports) where TState : CanonicalDevice
    {
        var values = reports.DistinctBy(report => (report.Endpoint, report.Type, report.Variable)).Select(report => new ZwaveNodeValueDescriptor(
            "Notification", 0x71, report.Endpoint, report.Type, report.Variable, report.Variable, null, false, null, report.Variable)).ToList();
        await _plugin.IngestDiscoveredDeviceAsync(TestFrames.Discovered(Node, values));
        foreach (var (endpoint, type, variable, code) in reports)
        {
            await _plugin.IngestDeviceStateAsync(TestFrames.State(Node, 0x71, "Notification", type, variable, code, endpoint: endpoint));
        }
        return _host.DeviceEventSink.CanonicalStateChanges.Last().State.Should().BeOfType<TState>().Subject;
    }

    [Theory]
    [InlineData("Smoke Alarm")]
    [InlineData("CO Alarm")]
    public async Task A_detection_is_critical_and_only_for_the_detected_hazard(string type)
    {
        var state = await StateAfterAsync<SmokeCoDetectorDevice>(
            ("Smoke Alarm", "Sensor status", 0), ("CO Alarm", "Sensor status", 0), (type, "Sensor status", 2));

        state.SmokeDetected.Should().Be(type == "Smoke Alarm");
        state.CoDetected.Should().Be(type == "CO Alarm");
        state.AlarmState.Should().Be(AlarmStateTokens.Critical);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_detection_on_any_endpoint_is_critical(int endpoint)
    {
        var state = await StateAfterEndpointReportsAsync<SmokeCoDetectorDevice>(
            (1, "Smoke Alarm", "Sensor status", 0), (2, "Smoke Alarm", "Sensor status", 0), (endpoint, "Smoke Alarm", "Sensor status", 2));

        state.Should().BeEquivalentTo(new { SmokeDetected = true, AlarmState = AlarmStateTokens.Critical });
    }

    [Theory]
    [InlineData("Dust in device status", 8, true)]
    [InlineData("Alarm status", 3, null)]
    public async Task A_fault_or_a_test_on_another_endpoint_is_a_warning(string variable, int code, bool? fault)
    {
        var state = await StateAfterEndpointReportsAsync<SmokeCoDetectorDevice>(
            (1, "Smoke Alarm", "Sensor status", 0), (1, "Smoke Alarm", variable, 0), (2, "Smoke Alarm", variable, code));

        state.AlarmState.Should().Be(AlarmStateTokens.Warning);
        if (fault is not null) state.FaultDetected.Should().Be(fault);
    }

    [Fact]
    public async Task An_alarm_status_on_another_endpoint_is_a_number()
    {
        var state = await StateAfterEndpointReportsAsync<SmokeCoDetectorDevice>(
            (1, "Smoke Alarm", "Alarm status", 0), (2, "Smoke Alarm", "Alarm status", 3));

        state.UnmappedProperties!.Single().Should().Match<CanonicalUnmappedProperty>(property =>
            property.ValueType == UnmappedPropertyValueType.Number && property.CurrentValue == "3");
    }

    [Fact]
    public async Task An_idle_maintenance_report_does_not_clear_a_detection()
    {
        var state = await StateAfterAsync<SmokeCoDetectorDevice>(
            ("Smoke Alarm", "Sensor status", 1), ("Smoke Alarm", "Maintenance status", 0));

        state.Should().BeEquivalentTo(new { SmokeDetected = true, EndOfLife = false, AlarmState = AlarmStateTokens.Critical });
    }

    [Theory]
    [InlineData("Smoke Alarm", "Alarm status", 3, false, null, null, AlarmStateTokens.Warning)]
    [InlineData("Smoke Alarm", "Alarm status", 6, true, null, null, AlarmStateTokens.Normal)]
    [InlineData("Smoke Alarm", "Maintenance status", 4, null, true, null, AlarmStateTokens.Warning)]
    [InlineData("Smoke Alarm", "Maintenance status", 5, null, true, null, AlarmStateTokens.Warning)]
    [InlineData("Smoke Alarm", "Periodic inspection status", 7, null, null, true, AlarmStateTokens.Warning)]
    [InlineData("Smoke Alarm", "Dust in device status", 8, null, null, true, AlarmStateTokens.Warning)]
    [InlineData("CO Alarm", "Test status", 1, null, null, false, AlarmStateTokens.Normal)]
    [InlineData("CO Alarm", "Test status", 2, null, null, true, AlarmStateTokens.Warning)]
    [InlineData("CO Alarm", "Test status", 3, null, null, null, AlarmStateTokens.Normal)]
    [InlineData("CO Alarm", "Alarm status", 6, true, null, null, AlarmStateTokens.Normal)]
    [InlineData("CO Alarm", "Maintenance status", 5, null, true, null, AlarmStateTokens.Warning)]
    [InlineData("CO Alarm", "Periodic inspection status", 7, null, null, true, AlarmStateTokens.Warning)]
    public async Task A_status_without_a_detection_is_reported_beside_it(
        string type, string variable, int code, bool? muted, bool? endOfLife, bool? fault, string alarmState)
    {
        var state = await StateAfterAsync<SmokeCoDetectorDevice>((type, "Sensor status", 0), (type, variable, code));

        (state.SmokeDetected ?? state.CoDetected).Should().BeFalse();
        state.Should().BeEquivalentTo(new { Muted = muted, EndOfLife = endOfLife, FaultDetected = fault, AlarmState = alarmState });
    }

    [Theory]
    [InlineData("Combustible gas status", 1)]
    [InlineData("Combustible gas status", 2)]
    [InlineData("Toxic gas status", 3)]
    [InlineData("Toxic gas status", 4)]
    public async Task Combustible_and_toxic_gas_are_both_a_gas_detection(string variable, int code)
    {
        var state = await StateAfterAsync<GasDetectorDevice>(("Gas alarm", variable, code));

        state.Should().BeEquivalentTo(new { GasDetected = true, AlarmState = AlarmStateTokens.Critical });
    }

    [Theory]
    [InlineData("Alarm status", 5, null)]
    [InlineData("Maintenance status", 6, true)]
    public async Task A_gas_detector_test_or_replacement_is_a_warning(string variable, int code, bool? endOfLife)
    {
        var state = await StateAfterAsync<GasDetectorDevice>(("Gas alarm", "Combustible gas status", 0), ("Gas alarm", variable, code));

        state.Should().BeEquivalentTo(new { GasDetected = false, EndOfLife = endOfLife, AlarmState = AlarmStateTokens.Warning });
    }
}
