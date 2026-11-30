using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class CommandFacadeTests
{
    private const string AdapterInstanceId = "test-adapter";
    private const string WorkloadId = "zwave-adapter";

    private static (ZWavePlugin plugin, IWorkloadCommandSender sender) CreatePlugin(
        WorkloadCommandDispatch? dispatch = null,
        bool facadeGranted = true)
    {
        var deviceSink = Substitute.For<IDeviceEventSink>();
        var sender = Substitute.For<IWorkloadCommandSender>();
        sender.SendAdapterCommandAsync(Arg.Any<string>(), Arg.Any<AdapterCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadCommandDispatch>(
                dispatch ?? new WorkloadCommandDispatch(WorkloadCommandDispatchOutcome.Delivered, 1, 1, 0)));

        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(deviceSink);
        host.Logger.Returns(NullLogger.Instance);
        host.TryGet<IWorkloadCommandSender>().Returns(facadeGranted ? sender : null);

        var config = new Dictionary<string, string> { ["AdapterInstanceId"] = AdapterInstanceId };
        var plugin = new ZWavePlugin(Guid.NewGuid(), config, host);
        return (plugin, sender);
    }

    private static AdapterCommand CapturedCommand(IWorkloadCommandSender sender, out string workloadId)
    {
        var calls = sender.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IWorkloadCommandSender.SendAdapterCommandAsync))
            .ToList();
        calls.Should().NotBeEmpty("the plugin must dispatch through the facade");
        var args = calls.Last().GetArguments();
        workloadId = (string)args[0]!;
        return (AdapterCommand)args[1]!;
    }

    [Fact]
    public async Task SendDeviceCommand_Dispatches_SetValueAdapterCommand_ToTheAdapterWorkload()
    {
        var (plugin, sender) = CreatePlugin();

        await plugin.SendDeviceCommandAsync($"{AdapterInstanceId}:6", "state", "{\"state\":true}", CancellationToken.None);

        var command = CapturedCommand(sender, out var workloadId);
        workloadId.Should().Be(WorkloadId, "the plugin passes ONLY its logical manifest workload id; the facade resolves its own instances");
        command.CommandKind.Should().Be(ZwaveCommandKinds.SetValue);
        command.CorrelationId.Should().NotBe(Guid.Empty);

        var envelope = JsonSerializer.Deserialize<ZwaveCommandEnvelope>(command.PayloadJson!);
        envelope.Should().NotBeNull();
        envelope!.NodeId.Should().Be(6);
        envelope.CommandClass.Should().Be(ZWaveCommandClassMapper.CommandClassIds.SwitchBinary);
        envelope.Property.Should().Be("targetValue");
        JsonSerializer.Serialize(envelope.Value).Should().Contain("true");
    }

    [Fact]
    public async Task SendDeviceCommand_WhenFacadeMissing_ThrowsInvalidOperation_NotNullRef()
    {
        var (plugin, _) = CreatePlugin(facadeGranted: false);

        var act = async () => await plugin.SendDeviceCommandAsync($"{AdapterInstanceId}:6", "state", "{\"state\":true}", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>(
            "an ungranted workloads.command facade is an honest configuration error, not a NullReferenceException");
    }

    [Fact]
    public async Task SendDeviceCommand_WhenNoOnlineAdapter_Throws_WithDeliveryContext()
    {
        var (plugin, _) = CreatePlugin(
            dispatch: new WorkloadCommandDispatch(WorkloadCommandDispatchOutcome.NoSession, 1, 0, 0));

        var act = async () => await plugin.SendDeviceCommandAsync($"{AdapterInstanceId}:6", "state", "{\"state\":true}", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public void Creation_RefusesAdapterInstanceIdContainingColon()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(NullLogger.Instance);
        var config = new Dictionary<string, string> { ["AdapterInstanceId"] = "home:1" };

        var act = () => new ZWavePlugin(Guid.NewGuid(), config, host);

        act.Should().Throw<ArgumentException>().WithMessage("*':'*");
    }
}
