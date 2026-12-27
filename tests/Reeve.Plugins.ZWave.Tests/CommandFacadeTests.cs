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
        WorkloadCommandAwaitResult? answer = null,
        bool facadeGranted = true)
    {
        var deviceSink = Substitute.For<IDeviceEventSink>();
        var sender = Substitute.For<IWorkloadCommandSender>();
        sender.SendAdapterCommandAndAwaitAsync(Arg.Any<string>(), Arg.Any<AdapterCommand>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(answer ?? WorkloadCommandAwaitResult.Completed(new AdapterCommandResponse(Guid.Empty, true)));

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
            .Where(c => c.GetMethodInfo().Name == nameof(IWorkloadCommandSender.SendAdapterCommandAndAwaitAsync))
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

    public static TheoryData<WorkloadCommandAwaitResult, Type, string> UndoneCommands => new()
    {
        { WorkloadCommandAwaitResult.NoTarget, typeof(InvalidOperationException), "*No Z-Wave adapter*" },
        { WorkloadCommandAwaitResult.NoSession, typeof(InvalidOperationException), "*no session with Reeve*may still have been carried out*" },
        { WorkloadCommandAwaitResult.SendFailed, typeof(InvalidOperationException), "*faulted*may still have been carried out*" },
        { WorkloadCommandAwaitResult.Timeout, typeof(TimeoutException), "*did not answer in time*may still have been carried out*" },
        { Refused(ZwaveErrorCodes.SetValueFailed, "Node 6 did not take it"), typeof(InvalidOperationException), "Node 6 did not take it" },
        { Refused(ZwaveErrorCodes.ZwaveJsServerNotReady, "The Z-Wave controller is not available."), typeof(InvalidOperationException), "*controller is not available*" },
        { Refused("node_not_found", " "), typeof(InvalidOperationException), "*node_not_found*" },
        { Refused(ZwaveErrorCodes.CommandTimedOut, "Node 6 did not answer in time."), typeof(TimeoutException), "Node 6 did not answer in time." },
    };

    private static WorkloadCommandAwaitResult Refused(string code, string message) =>
        WorkloadCommandAwaitResult.Completed(new AdapterCommandResponse(Guid.Empty, false, code, message));

    [Theory]
    [MemberData(nameof(UndoneCommands))]
    public async Task A_command_that_was_not_carried_out_fails_with_the_reason(WorkloadCommandAwaitResult answer, Type exception, string message)
    {
        var (plugin, _) = CreatePlugin(answer);

        var act = async () => await plugin.SendDeviceCommandAsync($"{AdapterInstanceId}:6", "state", "{\"state\":true}", CancellationToken.None);

        (await act.Should().ThrowAsync<Exception>().WithMessage(message)).Which.Should().BeOfType(exception);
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
