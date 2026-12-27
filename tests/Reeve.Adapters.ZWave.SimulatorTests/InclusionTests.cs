using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Xunit;

namespace Reeve.Adapters.ZWave.SimulatorTests;

[Collection(SimulationCollection.Name)]
public sealed class InclusionTests(ZWaveSimulation simulation)
{
    private const int S2AccessControl = 2;

    private IInstanceActionFlow Flow =>
        ((IInstanceActionFlowProvider)simulation.Host.Plugin).InstanceActionFlows.Single(flow => flow.Label == "Add a Z-Wave device");

    private Task<ConfigFlowResult> SubmitAsync(string flowId, string stepId, Dictionary<string, object?>? answers = null) =>
        Flow.SubmitAsync(stepId, answers ?? [], new InstanceActionContext
        {
            FlowId = flowId,
            UserId = Guid.NewGuid(),
            PluginInstanceId = Guid.NewGuid(),
            ActionId = Flow.ActionId,
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
            HostServices = simulation.Host.Services,
        }, CancellationToken.None);

    private async Task<ConfigFlowResult> PollAsync(string flowId, string stepId)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (await timer.WaitForNextTickAsync(deadline.Token))
        {
            var result = await SubmitAsync(flowId, stepId);
            if (result is not ConfigFlowResult.Poll) return result;
        }
        throw new TimeoutException();
    }

    private static ConfigFlowStep NextStep(ConfigFlowResult result) => result.Should().BeOfType<ConfigFlowResult.NextStep>().Subject.Step;

    [Fact]
    public async Task An_insecure_device_joins_and_becomes_a_device_that_takes_commands()
    {
        const int node = 40;
        const string flowId = "insecure";
        await simulation.Network.PrepareToJoinAsync(node, "plain switch");

        var waiting = NextStep(await SubmitAsync(flowId, Flow.StartStep.Id, new() { ["Strategy"] = "Insecure" }));
        var finish = (await PollAsync(flowId, waiting.Id)).Should().BeOfType<ConfigFlowResult.Finish>().Subject;

        finish.FinalConfig["NodeId"].Should().Be(node);
        await simulation.DiscoveredAsync<DiscoveredSwitchDevice>(node);
        await simulation.Host.Input.SendDeviceCommandAsync(ZWaveSimulation.SourceId(node),
            DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Toggle("switch.channels[1].isOn", true)), CancellationToken.None);
        await simulation.CommandAsync(node, command => command.Value.GetBoolean());
    }

    [Fact]
    public async Task A_lock_joins_with_S2_after_the_grant_and_the_PIN_and_takes_encrypted_commands()
    {
        const int node = 41;
        const string flowId = "secure";
        await simulation.Network.PrepareToJoinAsync(node, "secure lock");

        var waiting = NextStep(await SubmitAsync(flowId, Flow.StartStep.Id, new() { ["Strategy"] = "Default" }));
        var grant = NextStep(await PollAsync(flowId, waiting.Id));
        grant.Fields!.Select(field => field.Name).Should().Equal($"Grant{S2AccessControl}");
        NextStep(await SubmitAsync(flowId, grant.Id, new() { [$"Grant{S2AccessControl}"] = true })).Id.Should().Be(waiting.Id);

        var pin = NextStep(await PollAsync(flowId, waiting.Id));
        var joining = simulation.Network.Joining(node)!;
        pin.Description.Should().Contain(joining.Dsk[5..]).And.NotContain(joining.Pin);
        NextStep(await SubmitAsync(flowId, pin.Id, new() { ["Pin"] = joining.Pin })).Id.Should().Be(waiting.Id);

        var finish = (await PollAsync(flowId, waiting.Id)).Should().BeOfType<ConfigFlowResult.Finish>().Subject;
        finish.FinalConfig["Description"].Should().Be($"Node {node} joined the network. It appears as a device once its interview finishes.");

        await simulation.DiscoveredAsync<DiscoveredLockDevice>(node);
        await simulation.Host.Input.SendDeviceCommandAsync(ZWaveSimulation.SourceId(node),
            DeviceCommand.Single(DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Locked)), CancellationToken.None);
        (await simulation.CommandAsync(node, command => command.Value.GetInt32() == 255)).SecurelyReceived.Should().BeTrue();
        await simulation.StateAsync<LockDevice>(node, state => state.LockState == LockStateTokens.Locked);

        var output = string.Join('\n', simulation.AdapterOutput);
        var frames = string.Join('\n', simulation.Host.Frames.Frames.Select(frame => frame.Envelope.Payload.ToString()));
        foreach (var key in simulation.Keys.Variables.Values)
        {
            output.Should().NotContainEquivalentOf(key);
            frames.Should().NotContainEquivalentOf(key);
        }
    }

    [Fact]
    public async Task A_cancelled_inclusion_leaves_the_controller_ready_for_the_next_one()
    {
        var waiting = NextStep(await SubmitAsync("cancelled", Flow.StartStep.Id, new() { ["Strategy"] = "Insecure" }));
        (await SubmitAsync("cancelled", waiting.Id)).Should().BeOfType<ConfigFlowResult.Poll>();
        (await SubmitAsync("competing", Flow.StartStep.Id, new() { ["Strategy"] = "Insecure" })).Should().BeOfType<ConfigFlowResult.Error>();

        var answered = simulation.Host.Responses.Count;
        await Flow.OnFlowEndedAsync("cancelled", ConfigFlowEndReason.Aborted, CancellationToken.None);
        await simulation.UntilAsync(() => simulation.Host.Responses.Skip(answered).FirstOrDefault(response => response.Success), "the controller to stop");

        const int node = 42;
        await simulation.Network.PrepareToJoinAsync(node, "plain switch");
        waiting = NextStep(await SubmitAsync("next", Flow.StartStep.Id, new() { ["Strategy"] = "Insecure" }));
        (await PollAsync("next", waiting.Id)).Should().BeOfType<ConfigFlowResult.Finish>().Which.FinalConfig["NodeId"].Should().Be(node);
    }
}
