using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Adapters.ZWave.SimulatorTests;

[Collection(SimulationCollection.Name)]
public sealed class SessionTests(ZWaveSimulation simulation)
{
    [Fact]
    public async Task A_reconnect_replays_the_network_without_changing_the_state_of_any_device()
    {
        await simulation.Network.ReportAsync(16, "BinarySensorCCReport", new { type = 12, value = true });
        await simulation.StateAsync<SensorDevice>(16, state => state.MotionDetected == true);
        var before = await simulation.StateAsync<LockDevice>(6, _ => true);
        var snapshots = simulation.Host.Frames.Snapshots().Count;

        await simulation.Host.DropSessionAsync();
        await simulation.UntilAsync(() => simulation.Host.Frames.Snapshots().Count > snapshots ? simulation : null, "a snapshot on the new session");
        await simulation.Network.ReportAsync(12, "BatteryCCReport", new { level = 55 });
        await simulation.StateAsync<SensorDevice>(12, state => state.BatteryLevel == 55);

        (await simulation.StateAsync<LockDevice>(6, _ => true)).LockState.Should().Be(before.LockState);
        (await simulation.StateAsync<SensorDevice>(16, _ => true)).MotionDetected.Should().BeTrue();
        simulation.Host.Services.DeviceEventSink.AvailabilityChanges.Should().NotContain(change => !change.Online && change.DeviceSourceId != ZWaveSimulation.SourceId(20));
    }

    [Fact]
    public async Task A_redescribe_with_an_interview_describes_the_node_again()
    {
        var result = await simulation.Host.Input.RedescribeDeviceAsync(
            ZWaveSimulation.SourceId(17), new RedescribeOptions { Interview = true }, CancellationToken.None);

        result.Should().BeOfType<RedescribeResult.Described>().Which.Devices.Should().ContainSingle().Which.Should().BeOfType<DiscoveredSensorDevice>();
    }
}
