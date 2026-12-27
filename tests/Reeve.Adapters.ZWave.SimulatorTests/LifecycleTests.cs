using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Diagnostics;
using Xunit;

namespace Reeve.Adapters.ZWave.SimulatorTests;

public sealed class LifecycleTests
{
    private const int Switch = 20;
    private const int NodesInTheNetwork = 25;
    private const int SleepingSensor = 27;

    private static readonly TimeSpan LongerThanTheInclusionLease = TimeSpan.FromSeconds(50);

    private static async Task BeginInclusionAsync(ZWaveSimulation simulation)
    {
        await simulation.DiscoveredAsync<DiscoveredSwitchDevice>(Switch);
        var flow = ((IInstanceActionFlowProvider)simulation.Host.Plugin).InstanceActionFlows.Single();
        await flow.SubmitAsync(flow.StartStep.Id, new Dictionary<string, object?> { ["Strategy"] = "Insecure" }, new InstanceActionContext
        {
            FlowId = "abandoned",
            UserId = Guid.NewGuid(),
            PluginInstanceId = Guid.NewGuid(),
            ActionId = flow.ActionId,
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
            HostServices = simulation.Host.Services,
        }, CancellationToken.None);
        await simulation.ControllerInclusionAsync(open: true);
    }

    [Fact]
    public async Task Stopping_the_adapter_takes_the_controller_out_of_inclusion_mode()
    {
        await using var simulation = await ZWaveSimulation.StartAsync([Switch]);
        await BeginInclusionAsync(simulation);

        await simulation.StopAdapterAsync();

        await simulation.ControllerInclusionAsync(open: false);
    }

    [Fact]
    public async Task An_inclusion_nobody_waits_for_ends_by_itself()
    {
        await using var simulation = await ZWaveSimulation.StartAsync([Switch]);
        await BeginInclusionAsync(simulation);

        await simulation.ControllerInclusionAsync(open: false, LongerThanTheInclusionLease);
    }

    [Fact]
    public async Task Every_device_keeps_its_type_and_values_when_the_adapter_restarts()
    {
        const int restarts = 3;
        await using var simulation = new ZWaveSimulation();
        await simulation.InitializeAsync();
        await simulation.UntilAsync(
            () => simulation.LastDiscovered().Count == NodesInTheNetwork && simulation.LastDiscovered().Values.Count(device => device is DiscoveredUnknownDevice) == 1 ? simulation : null,
            "the type of every node");
        var before = Descriptions(simulation);

        for (var restart = 1; restart <= restarts; restart++)
        {
            var snapshots = simulation.Host.Frames.Snapshots().Count;
            await simulation.RestartAdapterAsync();
            await simulation.UntilAsync(() => simulation.Host.Frames.Snapshots().Count > snapshots ? simulation : null, "the session of the new adapter");
            await ReachesTheHostAsync(simulation, level: 10 + restart);
            await simulation.UntilAsync(() => Descriptions(simulation).SequenceEqual(before) ? simulation : null, $"every device after restart {restart}");
            await ReachesTheHostAsync(simulation, level: 20 + restart);

            Descriptions(simulation).Should().Equal(before);
        }
    }

    [Fact]
    public async Task A_dead_and_a_sleeping_device_stay_the_devices_they_were_when_the_adapter_restarts()
    {
        await using var simulation = await ZWaveSimulation.StartAsync([Switch, SleepingSensor]);
        await simulation.DiscoveredAsync<DiscoveredSwitchDevice>(Switch);
        await simulation.Network.ReportAsync(SleepingSensor, "WakeUpCCWakeUpNotification", new { });
        await simulation.StateAsync<SensorDevice>(SleepingSensor, state => state.Temperature == 21.5);
        await simulation.Network.SetPoweredAsync(Switch, false);
        var announced = simulation.Announcements(Switch).Count;
        var announcedSensor = simulation.Announcements(SleepingSensor).Count;

        await simulation.RestartAdapterAsync();
        await simulation.AvailabilityAsync(Switch, online: false);
        await simulation.AvailabilityAsync(SleepingSensor, online: true);

        simulation.Announcements(Switch).Should().HaveCount(announced);
        simulation.Announcements(SleepingSensor).Skip(announcedSensor).Should().NotBeEmpty().And.AllBeOfType<DiscoveredSensorDevice>();
        var command = () => simulation.Host.Input.SendDeviceCommandAsync(ZWaveSimulation.SourceId(Switch),
            DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Toggle("switch.channels[1].isOn", true)), CancellationToken.None);
        await command.Should().ThrowAsync<InvalidOperationException>().WithMessage("The node did not acknowledge the command*");

        await simulation.Network.SetPoweredAsync(Switch, true);
        await simulation.Network.ReportAsync(Switch, "BinarySwitchCCReport", new { currentValue = false });
        await simulation.AvailabilityAsync(Switch, online: true);
        await command();
    }

    private static string[] Descriptions(ZWaveSimulation simulation) =>
        [.. simulation.LastDiscovered().OrderBy(device => device.Key, StringComparer.Ordinal)
            .Select(device => JsonSerializer.Serialize(device.Value, device.Value.GetType()))];

    private static async Task ReachesTheHostAsync(ZWaveSimulation simulation, int level)
    {
        await simulation.UntilAsync(
            () => simulation.AdapterOutput.Any(line => line.Contains("WebSocket connected to zwave-js-server", StringComparison.Ordinal)) ? simulation : null,
            "the adapter to listen to zwave-js");
        await simulation.Network.ReportAsync(12, "BatteryCCReport", new { level });
        await simulation.UntilAsync(() => simulation.LastBatteryLevel(12) == level ? simulation : null, $"battery level {level} in the host");
    }

    [Fact]
    public async Task An_unplugged_controller_takes_its_devices_offline_and_names_the_cause()
    {
        await using var simulation = await ZWaveSimulation.StartAsync([Switch]);
        await simulation.HealthAsync(PluginHealthStatus.Healthy);
        await simulation.DiscoveredAsync<DiscoveredSwitchDevice>(Switch);

        await simulation.Network.UnplugControllerAsync();

        await simulation.AvailabilityAsync(Switch, online: false);
        await simulation.UntilAsync(
            () => simulation.Host.Plugin.GetHealth() is { Status: PluginHealthStatus.Unhealthy } health
                && health.Message!.Contains("Failed to open the serial port", StringComparison.Ordinal) ? health : null,
            "the plugin to name the cause");
        var command = () => simulation.Host.Input.SendDeviceCommandAsync(ZWaveSimulation.SourceId(Switch),
            DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Toggle("switch.channels[1].isOn", true)), CancellationToken.None);
        await command.Should().ThrowAsync<InvalidOperationException>().WithMessage("The Z-Wave controller is not available.*");
    }

    [Theory]
    [InlineData("0123", "*S2 Authenticated key is not 32 hexadecimal characters*")]
    [InlineData(null, "*S0 network key and the S2 Authenticated key are the same*")]
    public async Task Refused_network_keys_are_named_and_zwave_js_is_not_started(string? key, string message)
    {
        var keys = new NetworkKeys();
        keys.Variables["ZWave__NetworkKeyS2Authenticated"] = key ?? keys.Variables["ZWave__NetworkKeyS0"];
        await using var simulation = await ZWaveSimulation.StartAsync([Switch], keys);

        var health = await simulation.HealthAsync(PluginHealthStatus.Unhealthy);

        health.Message.Should().Match(message);
        simulation.AdapterOutput.Should().NotContain(line => line.Contains("subprocess started", StringComparison.Ordinal));
    }
}
