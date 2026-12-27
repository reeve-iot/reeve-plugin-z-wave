using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class IncludeDeviceActionFlowTests
{
    private readonly List<ZwaveControlCommand> _awaited = [];
    private readonly List<ZwaveControlCommand> _stops = [];
    private readonly List<ZwaveControlCommand> _polls = [];
    private ZwaveInclusionStatus _status = Status(ZwaveInclusionPhases.Idle);
    private Func<ZwaveControlCommand, AdapterCommandResponse?> _refuse = _ => null;
    private WorkloadCommandAwaitOutcome _outcome = WorkloadCommandAwaitOutcome.Completed;
    private readonly IPluginHostServices _host;
    private readonly IInstanceActionFlow _flow;
    private readonly IPluginAuditSink _audit = Substitute.For<IPluginAuditSink>();

    public IncludeDeviceActionFlowTests()
    {
        _audit.WriteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<Guid?>(),
            Arg.Any<object?>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var sender = Substitute.For<IWorkloadCommandSender>();
        sender.SendAdapterCommandAndAwaitAsync(Arg.Any<string>(), Arg.Any<AdapterCommand>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(call => Respond(call.ArgAt<AdapterCommand>(1)));

        _host = Substitute.For<IPluginHostServices>();
        _host.AuditSink.Returns(_audit);
        _host.Logger.Returns(NullLogger.Instance);
        _host.DeviceEvents.Returns(Substitute.For<IDeviceEventSink>());
        _host.TryGet<IWorkloadCommandSender>().Returns(sender);

        var plugin = new ZWavePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["AdapterInstanceId"] = "a1" }, _host);
        _flow = plugin.InstanceActionFlows.Should().ContainSingle().Subject;
    }

    [Fact]
    public async Task Secure_inclusion_asks_for_the_grant_and_the_pin_and_finishes_with_the_new_node()
    {
        var waiting = await SubmitAsync(_flow.StartStep.Id, new() { ["Strategy"] = "Default" });
        var waitStep = waiting.Should().BeOfType<ConfigFlowResult.NextStep>().Subject.Step;
        waitStep.Mode.Should().Be(ConfigFlowStepMode.Polling);
        _awaited.Should().ContainSingle().Which.Should().Match<ZwaveControlCommand>(c => c.Action == "begin_inclusion" && c.Strategy == "Default");
        await _audit.Received(1).WriteAsync("plugin.zwave.begin_inclusion", "Plugin", Arg.Any<Guid?>(), Arg.Any<Guid?>(),
            Arg.Any<object?>(), Arg.Any<CancellationToken>());

        _status = Status(ZwaveInclusionPhases.WaitingForDevice);
        (await SubmitAsync(waitStep.Id, new())).Should().BeOfType<ConfigFlowResult.Poll>();

        _status = Status(ZwaveInclusionPhases.GrantSecurityClasses) with { RequestedSecurityClasses = [1, 7] };
        var grantStep = (await SubmitAsync(waitStep.Id, new())).Should().BeOfType<ConfigFlowResult.NextStep>().Subject.Step;
        grantStep.Fields!.Select(f => f.Name).Should().Equal("Grant1", "Grant7");

        var afterGrant = await SubmitAsync(grantStep.Id, new() { ["Grant1"] = true, ["Grant7"] = false });
        afterGrant.Should().BeOfType<ConfigFlowResult.NextStep>().Which.Step.Id.Should().Be(waitStep.Id);
        var grant = _awaited.Last();
        grant.Action.Should().Be("grant_security_classes");
        grant.SecurityClasses.Should().Equal(1);
        grant.FlowId.Should().Be("flow-1");

        _status = Status(ZwaveInclusionPhases.ValidateDsk) with { Dsk = "-22222-33333" };
        var pinStep = (await SubmitAsync(waitStep.Id, new())).Should().BeOfType<ConfigFlowResult.NextStep>().Subject.Step;
        pinStep.Description.Should().Contain("-22222-33333");

        (await SubmitAsync(pinStep.Id, new() { ["Pin"] = "1234" })).Should().BeOfType<ConfigFlowResult.Retry>();
        (await SubmitAsync(pinStep.Id, new() { ["Pin"] = "12345" })).Should().BeOfType<ConfigFlowResult.NextStep>();
        _awaited.Last().Should().Match<ZwaveControlCommand>(c => c.Action == "validate_dsk_and_enter_pin" && c.Pin == "12345" && c.FlowId == "flow-1");

        _status = Status(ZwaveInclusionPhases.Included) with { NodeId = 9, LowSecurity = false };
        var finish = (await SubmitAsync(waitStep.Id, new())).Should().BeOfType<ConfigFlowResult.Finish>().Subject;
        finish.FinalConfig["NodeId"].Should().Be(9);
    }

    [Fact]
    public async Task Secure_inclusion_without_network_keys_asks_the_operator_to_choose_again()
    {
        _refuse = c => c.Action == "begin_inclusion"
            ? new AdapterCommandResponse(c.CorrelationId, false, ZwaveErrorCodes.S2InclusionDisabled, "no keys")
            : null;

        var result = await SubmitAsync(_flow.StartStep.Id, new() { ["Strategy"] = "Default" });

        result.Should().BeOfType<ConfigFlowResult.Retry>();
    }

    [Fact]
    public async Task A_failed_inclusion_ends_the_flow_with_the_controller_reason()
    {
        var waitStep = ((ConfigFlowResult.NextStep)await SubmitAsync(_flow.StartStep.Id, new() { ["Strategy"] = "Insecure" })).Step;
        _status = Status(ZwaveInclusionPhases.Failed) with { Message = "The controller could not include the device." };

        var result = await SubmitAsync(waitStep.Id, new());

        result.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("could not include");
    }

    [Fact]
    public async Task The_PIN_is_asked_for_as_a_sensitive_answer()
    {
        _status = Status(ZwaveInclusionPhases.ValidateDsk) with { Dsk = "-11111-22222" };

        var step = (await SubmitAsync("include-wait", new())).Should().BeOfType<ConfigFlowResult.NextStep>().Subject.Step;

        step.Fields!.Single().Should().Match<PluginConfigField>(field => field.Sensitive && field.Type == PluginConfigFieldType.Password);
    }

    [Fact]
    public async Task An_adapter_without_a_session_is_reported_not_waited_for()
    {
        _outcome = WorkloadCommandAwaitOutcome.NoSession;

        var result = await SubmitAsync(_flow.StartStep.Id, new() { ["Strategy"] = "Insecure" });

        result.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("no session with Reeve");
    }

    [Fact]
    public async Task An_abandoned_flow_closes_inclusion_on_the_controller()
    {
        await _flow.OnFlowEndedAsync("flow-1", ConfigFlowEndReason.Aborted, CancellationToken.None);

        _stops.Should().ContainSingle().Which.Should().Match<ZwaveControlCommand>(c => c.Action == "stop_inclusion" && c.FlowId == "flow-1");
    }

    [Fact]
    public async Task Polls_tell_the_adapter_the_flow_is_still_alive()
    {
        var waitStep = ((ConfigFlowResult.NextStep)await SubmitAsync(_flow.StartStep.Id, new() { ["Strategy"] = "Insecure" })).Step;
        _status = Status(ZwaveInclusionPhases.WaitingForDevice);

        await SubmitAsync(waitStep.Id, new());

        _polls.Should().ContainSingle().Which.FlowId.Should().Be("flow-1");
    }

    [Fact]
    public async Task Begin_tells_the_adapter_which_flow_owns_the_inclusion()
    {
        await SubmitAsync(_flow.StartStep.Id, new() { ["Strategy"] = "Insecure" });

        _awaited.Should().ContainSingle().Which.FlowId.Should().Be("flow-1");
    }

    [Theory]
    [InlineData("poll-timeout")]
    [InlineData("poll-no-session")]
    [InlineData("failed")]
    [InlineData("not-running")]
    [InlineData("grant-refused")]
    [InlineData("pin-refused")]
    [InlineData("begin-timeout")]
    public async Task An_error_after_begin_closes_inclusion_on_the_controller(string failure)
    {
        var stepId = failure == "begin-timeout"
            ? _flow.StartStep.Id
            : ((ConfigFlowResult.NextStep)await SubmitAsync(_flow.StartStep.Id, new() { ["Strategy"] = "Default" })).Step.Id;
        var answers = new Dictionary<string, object?>();
        switch (failure)
        {
            case "begin-timeout":
                _outcome = WorkloadCommandAwaitOutcome.Timeout;
                answers["Strategy"] = "Default";
                break;
            case "poll-timeout":
                _outcome = WorkloadCommandAwaitOutcome.Timeout;
                break;
            case "poll-no-session":
                _outcome = WorkloadCommandAwaitOutcome.NoSession;
                break;
            case "failed":
                _status = Status(ZwaveInclusionPhases.Failed);
                break;
            case "not-running":
                _status = Status(ZwaveInclusionPhases.Idle);
                break;
            case "grant-refused":
                stepId = "include-grant";
                answers["Grant1"] = true;
                _refuse = c => c.Action == "grant_security_classes"
                    ? new AdapterCommandResponse(c.CorrelationId, false, ZwaveErrorCodes.InclusionPhaseMismatch, "not waiting")
                    : null;
                break;
            case "pin-refused":
                stepId = "include-pin";
                answers["Pin"] = "12345";
                _refuse = c => c.Action == "validate_dsk_and_enter_pin"
                    ? new AdapterCommandResponse(c.CorrelationId, false, ZwaveErrorCodes.InclusionPhaseMismatch, "not waiting")
                    : null;
                break;
        }

        var result = await SubmitAsync(stepId, answers);

        result.Should().BeOfType<ConfigFlowResult.Error>();
        _stops.Should().ContainSingle().Which.Should().Match<ZwaveControlCommand>(c => c.Action == "stop_inclusion" && c.FlowId == "flow-1");
    }

    [Fact]
    public async Task A_refused_pin_step_retry_keeps_inclusion_open()
    {
        var result = await SubmitAsync("include-pin", new() { ["Pin"] = "12" });

        result.Should().BeOfType<ConfigFlowResult.Retry>();
        _stops.Should().BeEmpty();
    }

    [Fact]
    public async Task A_low_security_join_without_a_reason_still_reads_as_a_sentence()
    {
        var waitStep = ((ConfigFlowResult.NextStep)await SubmitAsync(_flow.StartStep.Id, new() { ["Strategy"] = "Default" })).Step;
        _status = Status(ZwaveInclusionPhases.Included) with { NodeId = 5, LowSecurity = true };

        var finish = (await SubmitAsync(waitStep.Id, new())).Should().BeOfType<ConfigFlowResult.Finish>().Subject;

        var description = finish.FinalConfig["Description"].Should().BeOfType<string>().Subject;
        description.Should().Contain("lower security").And.NotContain(": .").And.NotContain("  ");
    }

    private Task<ConfigFlowResult> SubmitAsync(string stepId, Dictionary<string, object?> answers) =>
        _flow.SubmitAsync(stepId, answers, new InstanceActionContext
        {
            FlowId = "flow-1",
            UserId = Guid.NewGuid(),
            PluginInstanceId = Guid.NewGuid(),
            ActionId = _flow.ActionId,
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
            HostServices = _host,
        }, CancellationToken.None);

    private Task<WorkloadCommandAwaitResult> Respond(AdapterCommand command)
    {
        var control = Read(command);
        (control.Action == "stop_inclusion" ? _stops : _awaited).Add(control);
        if (_outcome != WorkloadCommandAwaitOutcome.Completed)
        {
            return Task.FromResult(new WorkloadCommandAwaitResult(_outcome, null));
        }

        var response = _refuse(control) ?? new AdapterCommandResponse(control.CorrelationId, true, null, null,
            control.Action == "inclusion_status" ? JsonSerializer.Serialize(_status) : null);
        if (control.Action == "inclusion_status")
        {
            _awaited.Remove(control);
            _polls.Add(control);
        }
        return Task.FromResult(WorkloadCommandAwaitResult.Completed(response));
    }

    private static ZwaveControlCommand Read(AdapterCommand command) =>
        JsonSerializer.Deserialize<ZwaveControlCommand>(command.PayloadJson!)!;

    private static ZwaveInclusionStatus Status(string phase) => new(phase, null, null, null, null, null, null);
}
