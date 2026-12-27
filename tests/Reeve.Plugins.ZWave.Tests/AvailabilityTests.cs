using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAuthoring.TestKit;
using NSubstitute;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class AvailabilityTests : IDisposable
{
    private readonly FakePluginHostServices _host = new();
    private readonly ZWavePlugin _plugin;

    public AvailabilityTests()
    {
        _host.With(Substitute.For<IWorkloadCommandSender>());
        _plugin = new ZWavePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["AdapterInstanceId"] = "home" }, _host);
    }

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
}
