using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Adapters.ZWave.SimulatorTests;

[Collection(SimulationCollection.Name)]
public sealed class CommandTests(ZWaveSimulation simulation)
{
    private const int CelsiusScale = 0;
    private const int FahrenheitScale = 1;

    private Task SendAsync(int node, DeviceType deviceType, DeviceCommandValue value) =>
        simulation.Host.Input.SendDeviceCommandAsync(ZWaveSimulation.SourceId(node), DeviceCommand.Single(deviceType, value), CancellationToken.None);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_switch_command_reaches_the_node_and_its_new_state_comes_back(bool isOn)
    {
        await SendAsync(4, DeviceType.Switch, DeviceCommandValue.Toggle("switch.channels[1].isOn", isOn));

        await simulation.CommandAsync(4, command => command.CommandClass == "Binary Switch" && command.Value.GetBoolean() == isOn);
        await simulation.StateAsync<SwitchDevice>(4, state => state.Channels.Single().IsOn == isOn);
    }

    [Fact]
    public async Task A_channel_command_switches_only_its_endpoint()
    {
        await SendAsync(5, DeviceType.Switch, DeviceCommandValue.Toggle("switch.channels[2].isOn", true));

        await simulation.CommandAsync(5, command => command is { CommandClass: "Binary Switch", Endpoint: 2 } && command.Value.GetBoolean());
        await simulation.StateAsync<SwitchDevice>(5, state => state.Channels.Single(channel => channel.Index == 2).IsOn);
        simulation.Network.Commands.Should().NotContain(command => command.Node == 5 && command.Endpoint != 2);
    }

    [Theory]
    [InlineData(LockStateTokens.Locked, 255)]
    [InlineData(LockStateTokens.Unlocked, 0)]
    public async Task A_lock_command_reaches_the_node_and_its_new_state_comes_back(string lockState, int mode)
    {
        await SendAsync(6, DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", lockState));

        await simulation.CommandAsync(6, command => command.CommandClass == "Door Lock" && command.Value.GetInt32() == mode);
        await simulation.StateAsync<LockDevice>(6, state => state.LockState == lockState);
    }

    [Theory]
    [InlineData(ClimateModeTokens.Cool, 2)]
    [InlineData(ClimateModeTokens.SystemOff, 0)]
    public async Task A_thermostat_mode_command_reaches_the_node_and_its_new_state_comes_back(string token, int mode)
    {
        await SendAsync(7, DeviceType.Climate, DeviceCommandValue.Enum("climate.mode", token));

        await simulation.CommandAsync(7, command => command.CommandClass == "Thermostat Mode" && command.Value.GetInt32() == mode);
        await simulation.StateAsync<ClimateDevice>(7, state => state.Mode == token);
    }

    [Theory]
    [InlineData("climate.heatingSetpoint", 1, 19)]
    [InlineData("climate.coolingSetpoint", 2, 25)]
    [InlineData("climate.targetTemperature", 1, 21.5)]
    public async Task A_setpoint_command_reaches_the_matching_setpoint_of_the_node(string capability, int setpointType, double celsius)
    {
        await SendAsync(7, DeviceType.Climate, DeviceCommandValue.Number(capability, celsius));

        await simulation.CommandAsync(7, command =>
            command is { CommandClass: "Thermostat Setpoint", Scale: CelsiusScale } && command.SetpointType == setpointType && command.Value.GetDouble() == celsius);
    }

    [Fact]
    public async Task A_fahrenheit_thermostat_receives_fahrenheit_and_reports_celsius()
    {
        await SendAsync(8, DeviceType.Climate, DeviceCommandValue.Number("climate.targetTemperature", 25));

        await simulation.CommandAsync(8, command =>
            command is { CommandClass: "Thermostat Setpoint", SetpointType: 1, Scale: FahrenheitScale } && command.Value.GetDouble() == 77);
        await simulation.StateAsync<ClimateDevice>(8, state => state.TargetTemperature is > 24.9 and < 25.1);
    }

    [Fact]
    public async Task A_command_the_node_refuses_fails()
    {
        var command = () => SendAsync(8, DeviceType.Climate, DeviceCommandValue.Number("climate.coolingSetpoint", 90));

        await command.Should().ThrowAsync<InvalidOperationException>().WithMessage("Node 8 did not take *");
    }

    [Fact]
    public async Task A_node_without_power_fails_its_command_and_is_offline_until_it_reports_again()
    {
        await simulation.DiscoveredAsync<DiscoveredSwitchDevice>(20);
        await simulation.Network.SetPoweredAsync(20, false);
        var command = () => SendAsync(20, DeviceType.Switch, DeviceCommandValue.Toggle("switch.channels[1].isOn", true));

        await command.Should().ThrowAsync<InvalidOperationException>().WithMessage("The node did not acknowledge the command*");
        await simulation.AvailabilityAsync(20, online: false);

        await simulation.Network.SetPoweredAsync(20, true);
        await simulation.Network.ReportAsync(20, "BinarySwitchCCReport", new { currentValue = false });
        await simulation.AvailabilityAsync(20, online: true);
        await command();
    }

    [Fact]
    public async Task A_command_for_a_light_is_refused()
    {
        var command = () => SendAsync(2, DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true));

        await command.Should().ThrowAsync<InvalidOperationException>().WithMessage("*switches, door locks and thermostats*");
    }
}
