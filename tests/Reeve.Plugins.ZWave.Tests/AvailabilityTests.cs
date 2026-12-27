using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAuthoring.TestKit;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class AvailabilityTests : IDisposable
{
    private readonly FakePluginHostServices _host = new();
    private readonly ZWavePlugin _plugin;

    private readonly IWorkloadCommandSender _sender = Substitute.For<IWorkloadCommandSender>();
    private readonly FakeTimeProvider _time = new();

    public AvailabilityTests()
    {
        _host.With(_sender);
        _plugin = new ZWavePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["AdapterInstanceId"] = "home" }, _host) { Time = _time };
    }

    private void SessionIs(WorkloadSessionOwnership ownership) =>
        _sender.GetSessionOwnershipAsync("zwave-adapter", Arg.Any<CancellationToken>()).Returns(new ValueTask<WorkloadSessionOwnership>(ownership));

    public void Dispose() => _host.Dispose();

    private Task ReportAsync(string externalId, Dictionary<string, object> telemetry) =>
        _plugin.IngestDeviceStateAsync(new DeviceStateMessage(externalId, telemetry));

    private Task ControllerAsync(bool ready, string? error = null)
    {
        var telemetry = new Dictionary<string, object> { [ZWaveStateTelemetryKeys.ControllerReady] = ready };
        if (error is not null) telemetry[ZWaveStateTelemetryKeys.ControllerError] = error;
        return ReportAsync(ZWaveStateExternalIds.ControllerOf("workload"), telemetry);
    }

    private IEnumerable<(string Device, bool Online)> Availability =>
        _host.DeviceEventSink.AvailabilityChanges.Select(change => (change.DeviceSourceId, change.Online));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_adapter_decides_whether_a_node_is_available(bool reachable)
    {
        await ReportAsync("workload:7", new() { [ZWaveStateTelemetryKeys.NodeReachable] = reachable });

        Availability.Should().Equal(("home:7", reachable));
        _host.DeviceEventSink.StateChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task A_lost_controller_takes_every_device_offline_and_makes_the_plugin_unhealthy_with_the_cause()
    {
        await _plugin.IngestDiscoveredDeviceAsync(TestFrames.Discovered(5, []));
        await _plugin.IngestDiscoveredDeviceAsync(TestFrames.Discovered(6, []));

        await ControllerAsync(ready: false, "Failed to open the serial port (ZW0100)");

        Availability.Should().BeEquivalentTo([("home:5", false), ("home:6", false)]);
        _plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Unhealthy);
        _plugin.GetHealth().Message.Should().Contain("Failed to open the serial port (ZW0100)");
    }

    [Fact]
    public async Task The_plugin_is_healthy_only_once_the_adapter_reports_its_controller()
    {
        _plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Unknown);

        await ControllerAsync(ready: false, "gone");
        await ControllerAsync(ready: true);

        _plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Theory]
    [InlineData(WorkloadSessionOwnership.NoSession, "*not connected to Reeve*")]
    [InlineData(WorkloadSessionOwnership.Remote, "*Another backend replica holds the session*")]
    public async Task The_plugin_does_not_vouch_for_a_controller_whose_adapter_it_does_not_hear(WorkloadSessionOwnership ownership, string message)
    {
        SessionIs(WorkloadSessionOwnership.Local);
        await _plugin.StartAsync(CancellationToken.None);
        await ControllerAsync(ready: true);
        _plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);

        SessionIs(ownership);
        _time.Advance(ZWavePlugin.SessionCheckInterval);

        _plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Unknown);
        _plugin.GetHealth().Message.Should().Match(message);
        await _plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_command_that_finds_no_session_is_enough_to_doubt_the_controller()
    {
        await ControllerAsync(ready: true);
        _sender.SendAdapterCommandAndAwaitAsync(Arg.Any<string>(), Arg.Any<AdapterCommand>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadCommandAwaitResult.NoSession);

        await FluentActions.Awaiting(() => _plugin.SendDeviceCommandAsync("home:7", "state", "{\"state\":true}", CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();

        _plugin.GetHealth().Message.Should().Contain("not connected to Reeve");
    }

    [Theory]
    [InlineData(true, "Z-Wave node 7 is dead*")]
    [InlineData(false, "Z-Wave node 7 is not ready or has left the network*")]
    public async Task A_command_to_a_node_that_was_not_described_names_the_reason(bool dead, string message)
    {
        if (dead) await ReportAsync("workload:7", new() { [ZWaveStateTelemetryKeys.NodeReachable] = false });
        var command = DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Toggle("switch.channels[1].isOn", true));

        await FluentActions.Awaiting(() => _plugin.SendDeviceCommandAsync("home:7", command, CancellationToken.None))
            .Should().ThrowAsync<KeyNotFoundException>().WithMessage(message);
    }

    [Fact]
    public async Task A_command_to_a_dead_node_that_left_the_network_does_not_call_it_dead()
    {
        await ReportAsync("workload:7", new() { [ZWaveStateTelemetryKeys.NodeReachable] = false });
        await ReportAsync("workload:7", new() { [ZWaveStateTelemetryKeys.NodeRemoved] = true });
        var command = DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Toggle("switch.channels[1].isOn", true));

        await FluentActions.Awaiting(() => _plugin.SendDeviceCommandAsync("home:7", command, CancellationToken.None))
            .Should().ThrowAsync<KeyNotFoundException>().WithMessage("*has left the network*");
    }

    [Fact]
    public async Task The_diagnostics_count_the_dead_nodes_that_were_not_described()
    {
        await ReportAsync("workload:7", new() { [ZWaveStateTelemetryKeys.NodeReachable] = false });
        (await UndescribedDeadNodesAsync()).Should().Be(1);

        await ReportAsync("workload:7", new() { [ZWaveStateTelemetryKeys.NodeReachable] = true });
        (await UndescribedDeadNodesAsync()).Should().Be(0);
    }

    private async Task<object?> UndescribedDeadNodesAsync() =>
        (await _plugin.CollectAsync(CancellationToken.None))["undescribedDeadNodeCount"];
}
