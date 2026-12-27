using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Adapters.ZWave.Contracts;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public sealed class SessionBridgeInclusionTests : IAsyncLifetime
{
    private const string InstanceId = "test-adapter";
    private const string Key = "00112233445566778899AABBCCDDEEFF";

    private readonly FakeZwaveJsWebSocketClient _ws = new();
    private readonly SessionTestGateway _gateway = new();
    private readonly ManualTimeProvider _time = new(DateTimeOffset.Parse("2026-11-20T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private SessionBridge _bridge = null!;
    private WorkloadSessionClient _client = null!;
    private CancellationTokenSource _cts = null!;
    private Task _clientLoop = null!;

    public async ValueTask InitializeAsync()
    {
        var options = Options.Create(new ZWaveAdapterOptions
        {
            AdapterInstanceId = InstanceId,
            NetworkKeyS0 = Key,
            NetworkKeyS2Unauthenticated = Key,
            NetworkKeyS2Authenticated = Key,
            NetworkKeyS2AccessControl = Key,
        });
        _bridge = new SessionBridge(
            NullLogger<SessionBridge>.Instance,
            options,
            _ws,
            supervisor: null!,
            metrics: new ZWaveMetrics(),
            transportFactory: _gateway,
            healthSource: new FakeHealthSource { IsHealthy = true },
            timeProvider: _time);

        var sessionOptions = new WorkloadSessionOptions
        {
            GatewayUrl = new Uri($"ws://mock/ws/workloads/{InstanceId}"),
            WorkloadToken = "rwt_test",
            InstanceId = InstanceId,
            AppVersion = "1.0.0",
            SpecHash = "sha256:" + new string('a', 64),
            Protocol = new ProtocolRange(ProtocolConstants.Version, ProtocolConstants.Version)
        };

        static Task NoDelay(TimeSpan _, CancellationToken __) => Task.CompletedTask;
        _client = new WorkloadSessionClient(sessionOptions, _gateway, _bridge, observer: null, delay: NoDelay, heartbeatDelay: NoDelay);
        _bridge.AttachClientForTest(_client);

        _cts = new CancellationTokenSource();
        _clientLoop = Task.Run(() => _client.RunAsync(_cts.Token));

        await _gateway.WaitForSnapshotAsync(1, _cts.Token);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _clientLoop; } catch { }
        await _client.DisposeAsync();
    }

    [Fact]
    public async Task A_begin_waits_until_zwave_js_has_answered_a_running_stop()
    {
        var stopped = new TaskCompletionSource<ZwaveJsResultEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ws.StopInclusionResponder = () => stopped.Task;

        var stop = HandleAsync(new ZwaveControlCommand(InstanceId, Guid.NewGuid(), "stop_inclusion", null, null));
        var begin = HandleAsync(new ZwaveControlCommand(InstanceId, Guid.NewGuid(), "begin_inclusion", null, "Insecure"));
        _ws.ControlActions.Should().Equal("stop_inclusion");

        stopped.SetResult(new ZwaveJsResultEnvelope("m", true, null, null, null));

        (await stop).Success.Should().BeTrue();
        (await begin).Success.Should().BeTrue();
        _ws.ControlActions.Should().Equal("stop_inclusion", "begin_inclusion");
    }

    private Task<AdapterCommandResponse> HandleAsync(ZwaveControlCommand command) =>
        _bridge.HandleCommandAsync(
            new AdapterCommand(SessionBridge.ControlCommandKind, command.CorrelationId, JsonSerializer.Serialize(command)), _cts.Token).AsTask();

    [Theory]
    [InlineData("Default", 0)]
    [InlineData("Insecure", 2)]
    [InlineData("SecurityS0", 3)]
    [InlineData("SecurityS2", 4)]
    [InlineData(null, 2)]
    public async Task Begin_inclusion_sends_the_numeric_strategy_zwave_js_expects(string? strategy, int expected)
    {
        var response = await ControlAsync("begin_inclusion", strategy: strategy);

        response.Success.Should().BeTrue();
        _ws.LastBeginInclusion!.Options.Strategy.Should().Be(expected);
    }

    [Fact]
    public async Task An_unknown_strategy_is_refused_before_zwave_js_is_called()
    {
        var response = await ControlAsync("begin_inclusion", strategy: "SmartStart");

        response.ErrorCode.Should().Be(ZwaveErrorCodes.InvalidStrategy);
        _ws.LastBeginInclusion.Should().BeNull();
    }

    [Fact]
    public async Task A_controller_that_does_not_start_inclusion_is_reported_as_a_failure()
    {
        _ws.NextResult = new ZwaveJsResultEnvelope("m", true, new System.Text.Json.Nodes.JsonObject { ["success"] = false }, null, null);

        var response = await ControlAsync("begin_inclusion", strategy: "Default");

        response.Success.Should().BeFalse();
        (await StatusAsync()).Phase.Should().Be(ZwaveInclusionPhases.Idle);
    }

    [Fact]
    public async Task Secure_inclusion_walks_the_grant_and_pin_callbacks_to_an_included_node()
    {
        await ControlAsync("begin_inclusion", strategy: "Default");
        (await StatusAsync()).Phase.Should().Be(ZwaveInclusionPhases.WaitingForDevice);

        await _ws.RaiseInclusionProgressAsync(new ZwaveJsInclusionEvent("grant security classes",
            RequestedSecurityClasses: [1, 0], ClientSideAuth: false));
        var grant = await StatusAsync();
        grant.Phase.Should().Be(ZwaveInclusionPhases.GrantSecurityClasses);
        grant.RequestedSecurityClasses.Should().Equal(1, 0);

        (await ControlAsync("grant_security_classes", securityClasses: [1])).Success.Should().BeTrue();
        var sentGrant = _ws.SentCommands.Should().ContainSingle().Subject;
        sentGrant.Command.Should().Be("controller.grant_security_classes");
        sentGrant.Args.Should().BeEquivalentTo(new GrantSecurityClassesArgs(new InclusionGrant([1], false)));
        (await StatusAsync()).Phase.Should().Be(ZwaveInclusionPhases.WaitingForDevice);

        await _ws.RaiseInclusionProgressAsync(new ZwaveJsInclusionEvent("validate dsk and enter pin", Dsk: "-11111-22222"));
        var pin = await StatusAsync();
        pin.Phase.Should().Be(ZwaveInclusionPhases.ValidateDsk);
        pin.Dsk.Should().Be("-11111-22222");

        (await ControlAsync("validate_dsk_and_enter_pin", pin: "12345")).Success.Should().BeTrue();
        _ws.SentCommands.Last().Command.Should().Be("controller.validate_dsk_and_enter_pin");
        _ws.SentCommands.Last().Args.Should().BeEquivalentTo(new ValidateDskAndEnterPinArgs("12345"));

        await _ws.RaiseInclusionProgressAsync(new ZwaveJsInclusionEvent("node added", NodeId: 9, LowSecurity: false));
        var included = await StatusAsync();
        included.Phase.Should().Be(ZwaveInclusionPhases.Included);
        included.NodeId.Should().Be(9);
        included.LowSecurity.Should().BeFalse();
    }

    [Fact]
    public async Task An_aborted_bootstrap_still_ends_in_the_low_security_node_zwave_js_adds()
    {
        await ControlAsync("begin_inclusion", strategy: "Default");
        await _ws.RaiseInclusionProgressAsync(new ZwaveJsInclusionEvent("inclusion aborted"));
        (await StatusAsync()).Phase.Should().Be(ZwaveInclusionPhases.WaitingForDevice);

        await _ws.RaiseInclusionProgressAsync(new ZwaveJsInclusionEvent("node added", NodeId: 4, LowSecurity: true));

        var status = await StatusAsync();
        status.Phase.Should().Be(ZwaveInclusionPhases.Included);
        status.LowSecurity.Should().BeTrue();
    }

    [Fact]
    public async Task A_grant_nobody_asked_for_is_refused()
    {
        await ControlAsync("begin_inclusion", strategy: "Default");

        var response = await ControlAsync("grant_security_classes", securityClasses: [1]);

        response.ErrorCode.Should().Be(ZwaveErrorCodes.InclusionPhaseMismatch);
        _ws.SentCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task A_node_added_outside_an_inclusion_leaves_the_status_idle()
    {
        await _ws.RaiseInclusionProgressAsync(new ZwaveJsInclusionEvent("node added", NodeId: 3));

        (await StatusAsync()).Phase.Should().Be(ZwaveInclusionPhases.Idle);
    }

    [Fact]
    public async Task A_dropped_session_fails_a_running_inclusion()
    {
        await ControlAsync("begin_inclusion", strategy: "Default");

        await _ws.RaiseDisconnectedAsync("closed");

        (await StatusAsync()).Phase.Should().Be(ZwaveInclusionPhases.Failed);
    }

    [Fact]
    public async Task Stopping_inclusion_returns_the_status_to_idle()
    {
        await ControlAsync("begin_inclusion", strategy: "Default");

        await ControlAsync("stop_inclusion");

        (await StatusAsync()).Phase.Should().Be(ZwaveInclusionPhases.Idle);
    }

    [Theory]
    [InlineData(ZwaveInclusionPhases.WaitingForDevice)]
    [InlineData(ZwaveInclusionPhases.GrantSecurityClasses)]
    [InlineData(ZwaveInclusionPhases.ValidateDsk)]
    public async Task A_second_begin_is_refused_and_leaves_the_running_inclusion_untouched(string phase)
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        await DriveToAsync(phase);
        var before = await StatusAsync();
        var beginsBefore = _ws.LastBeginInclusion;

        var response = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");

        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be(ZwaveErrorCodes.InclusionAlreadyRunning);
        (await StatusAsync()).Should().BeEquivalentTo(before);
        _ws.LastBeginInclusion.Should().BeSameAs(beginsBefore);
    }

    [Fact]
    public async Task A_begin_that_throws_returns_the_status_to_idle()
    {
        _ws.BeginInclusionResponder = _ => throw new InvalidOperationException("socket closed");

        var response = await ControlAsync("begin_inclusion", strategy: "Default");

        response.Success.Should().BeFalse();
        (await StatusAsync()).Phase.Should().Be(ZwaveInclusionPhases.Idle);
    }

    [Fact]
    public async Task Stopping_at_the_grant_step_refuses_every_class_so_zwave_js_aborts_bootstrap()
    {
        await ControlAsync("begin_inclusion", strategy: "Default");
        await DriveToAsync(ZwaveInclusionPhases.GrantSecurityClasses);

        await ControlAsync("stop_inclusion");

        var answer = _ws.SentCommands.Should().ContainSingle().Subject;
        answer.Command.Should().Be("controller.grant_security_classes");
        answer.Args.Should().BeEquivalentTo(new GrantSecurityClassesArgs(new InclusionGrant([], false)));
        _ws.LastControlAction.Should().Be("stop_inclusion");
        (await StatusAsync()).Phase.Should().Be(ZwaveInclusionPhases.Idle);
    }

    [Fact]
    public async Task Stopping_at_the_pin_step_answers_with_a_pin_zwave_js_rejects()
    {
        await ControlAsync("begin_inclusion", strategy: "Default");
        await DriveToAsync(ZwaveInclusionPhases.ValidateDsk);

        await ControlAsync("stop_inclusion");

        var answer = _ws.SentCommands.Should().ContainSingle().Subject;
        answer.Command.Should().Be("controller.validate_dsk_and_enter_pin");
        var pin = answer.Args.Should().BeOfType<ValidateDskAndEnterPinArgs>().Subject.Pin;
        System.Text.RegularExpressions.Regex.IsMatch(pin, "^[0-9]{5}$").Should().BeFalse();
        (await StatusAsync()).Phase.Should().Be(ZwaveInclusionPhases.Idle);
    }

    [Fact]
    public async Task A_stop_from_another_flow_leaves_the_running_inclusion_open()
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");

        var response = await ControlAsync("stop_inclusion", flowId: "flow-1");

        response.Success.Should().BeFalse();
        _ws.LastControlAction.Should().Be("begin_inclusion");
        (await StatusAsync()).Phase.Should().Be(ZwaveInclusionPhases.WaitingForDevice);

        (await ControlAsync("stop_inclusion", flowId: "flow-2")).Success.Should().BeTrue();
        (await StatusAsync()).Phase.Should().Be(ZwaveInclusionPhases.Idle);
    }

    [Fact]
    public async Task A_waiting_inclusion_whose_flow_stopped_polling_is_taken_over_by_a_new_flow()
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        _time.Advance(TimeSpan.FromMinutes(5));

        var response = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");

        response.Success.Should().BeTrue();
        _ws.ControlActions.Should().Equal("begin_inclusion", "stop_inclusion", "begin_inclusion");
        (await ControlAsync("stop_inclusion", flowId: "flow-1")).Success.Should().BeFalse();
        (await ControlAsync("stop_inclusion", flowId: "flow-2")).Success.Should().BeTrue();
    }

    [Fact]
    public async Task A_flow_that_keeps_polling_keeps_its_inclusion()
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        for (var i = 0; i < 10; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(20));
            (await StatusAsync("flow-1")).Phase.Should().Be(ZwaveInclusionPhases.WaitingForDevice);
        }

        var response = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");

        response.ErrorCode.Should().Be(ZwaveErrorCodes.InclusionAlreadyRunning);
        _ws.ControlActions.Should().Equal("begin_inclusion");
    }

    [Theory]
    [InlineData(ZwaveInclusionPhases.GrantSecurityClasses)]
    [InlineData(ZwaveInclusionPhases.ValidateDsk)]
    public async Task A_bootstrap_waiting_for_an_answer_is_never_taken_over(string phase)
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        await DriveToAsync(phase);
        _time.Advance(TimeSpan.FromHours(1));

        var response = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");

        response.ErrorCode.Should().Be(ZwaveErrorCodes.InclusionAlreadyRunning);
        (await StatusAsync()).Phase.Should().Be(phase);
    }

    [Fact]
    public async Task A_stop_still_reaches_zwave_js_when_answering_the_pending_request_fails()
    {
        await ControlAsync("begin_inclusion", strategy: "Default");
        await DriveToAsync(ZwaveInclusionPhases.GrantSecurityClasses);
        _ws.SendCommandResponder = _ => throw new TimeoutException("zwave-js did not answer");

        await ControlAsync("stop_inclusion");

        _ws.LastControlAction.Should().Be("stop_inclusion");
        (await StatusAsync()).Phase.Should().Be(ZwaveInclusionPhases.Idle);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("thrown")]
    [InlineData("dropped")]
    public async Task An_inclusion_that_ended_does_not_keep_refusing_other_flows(string ending)
    {
        if (ending == "refused")
        {
            _ws.NextResult = new ZwaveJsResultEnvelope("m", true, new System.Text.Json.Nodes.JsonObject { ["success"] = false }, null, null);
        }
        if (ending == "thrown")
        {
            _ws.BeginInclusionResponder = _ => throw new InvalidOperationException("socket closed");
        }
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        if (ending == "dropped")
        {
            await _ws.RaiseDisconnectedAsync("closed");
        }
        _ws.NextResult = new ZwaveJsResultEnvelope("m", true, null, null, null);

        var response = await ControlAsync("stop_inclusion", flowId: "flow-2");

        response.Success.Should().BeTrue();
        _ws.LastControlAction.Should().Be("stop_inclusion");
    }

    [Theory]
    [InlineData("granted")]
    [InlineData("aborted")]
    public async Task Returning_to_waiting_after_a_long_bootstrap_step_renews_the_lease(string resumed)
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        await DriveToAsync(ZwaveInclusionPhases.GrantSecurityClasses);
        _time.Advance(TimeSpan.FromMinutes(2));
        if (resumed == "granted")
        {
            (await ControlAsync("grant_security_classes", securityClasses: [1], flowId: "flow-1")).Success.Should().BeTrue();
        }
        else
        {
            await _ws.RaiseInclusionProgressAsync(new ZwaveJsInclusionEvent("inclusion aborted"));
        }
        (await StatusAsync()).Phase.Should().Be(ZwaveInclusionPhases.WaitingForDevice);

        var response = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");

        response.ErrorCode.Should().Be(ZwaveErrorCodes.InclusionAlreadyRunning);
        _ws.ControlActions.Should().Equal("begin_inclusion");
    }

    [Fact]
    public async Task A_flow_whose_inclusion_was_taken_over_can_neither_read_nor_answer_it()
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        _time.Advance(TimeSpan.FromMinutes(5));
        (await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2")).Success.Should().BeTrue();
        await DriveToAsync(ZwaveInclusionPhases.GrantSecurityClasses);

        (await ControlAsync("inclusion_status", flowId: "flow-1")).Success.Should().BeFalse();
        var foreignGrant = await ControlAsync("grant_security_classes", securityClasses: [1], flowId: "flow-1");

        foreignGrant.ErrorCode.Should().Be(ZwaveErrorCodes.InclusionPhaseMismatch);
        _ws.SentCommands.Should().BeEmpty();
        (await StatusAsync("flow-2")).Phase.Should().Be(ZwaveInclusionPhases.GrantSecurityClasses);
        (await ControlAsync("grant_security_classes", securityClasses: [1], flowId: "flow-2")).Success.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("flow-2")]
    public async Task Only_the_owning_flow_s_polls_renew_the_lease(string? poller)
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        _time.Advance(TimeSpan.FromSeconds(20));
        await ControlAsync("inclusion_status", flowId: poller);
        _time.Advance(TimeSpan.FromSeconds(15));

        var response = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-3");

        response.Success.Should().BeTrue("a poll from another flow or from no flow says nothing about the owner");
        _ws.ControlActions.Should().Equal("begin_inclusion", "stop_inclusion", "begin_inclusion");
    }

    [Theory]
    [InlineData(29_999, false)]
    [InlineData(30_000, true)]
    [InlineData(30_001, true)]
    public async Task The_lease_runs_out_after_thirty_seconds_without_an_owner_poll(int silentMs, bool takenOver)
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        _time.Advance(TimeSpan.FromMilliseconds(silentMs));

        var response = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");

        response.Success.Should().Be(takenOver);
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("fails")]
    public async Task A_takeover_whose_stop_does_not_reach_the_controller_leaves_the_old_inclusion_in_place(string stop)
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        _time.Advance(TimeSpan.FromMinutes(5));
        _ws.StopInclusionResponder = stop switch
        {
            "throws" => () => throw new TimeoutException("zwave-js did not answer"),
            _ => () => Task.FromResult(new ZwaveJsResultEnvelope("m", false, null, "socket_closed", "closed")),
        };

        var response = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");

        response.ErrorCode.Should().Be(ZwaveErrorCodes.InclusionAlreadyRunning);
        _ws.ControlActions.Should().Equal("begin_inclusion", "stop_inclusion");
        (await StatusAsync("flow-1")).Phase.Should().Be(ZwaveInclusionPhases.WaitingForDevice);
    }

    [Fact]
    public async Task A_takeover_finds_the_controller_idle_when_it_has_nothing_to_stop()
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        _time.Advance(TimeSpan.FromMinutes(5));
        _ws.StopInclusionResponder = () => Task.FromResult(ControllerAnswer(false));

        var response = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");

        response.Success.Should().BeTrue("zwave-js answers false to a stop when it is not including, so the controller is idle");
        _ws.ControlActions.Should().Equal("begin_inclusion", "stop_inclusion", "begin_inclusion");
        (await ControlAsync("inclusion_status", flowId: "flow-1")).Success.Should().BeFalse();
        (await StatusAsync("flow-2")).Phase.Should().Be(ZwaveInclusionPhases.WaitingForDevice);
    }

    [Fact]
    public async Task A_takeover_the_controller_refuses_to_begin_leaves_the_old_inclusion_in_place()
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        _time.Advance(TimeSpan.FromMinutes(5));
        _ws.StopInclusionResponder = () => Task.FromResult(ControllerAnswer(false));
        _ws.BeginInclusionResponder = _ => Task.FromResult(ControllerAnswer(false));

        var response = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");

        response.ErrorCode.Should().Be(ZwaveErrorCodes.InclusionAlreadyRunning);
        (await StatusAsync("flow-1")).Phase.Should().Be(ZwaveInclusionPhases.WaitingForDevice);
        (await ControlAsync("stop_inclusion", flowId: "flow-2")).Success.Should().BeFalse();
    }

    [Fact]
    public async Task A_takeover_is_refused_when_another_inclusion_started_while_it_was_stopping()
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        _time.Advance(TimeSpan.FromMinutes(5));
        var concurrentBegin = Task.CompletedTask;
        _ws.StopInclusionResponder = async () =>
        {
            _ws.StopInclusionResponder = null;
            await _ws.RaiseInclusionProgressAsync(new ZwaveJsInclusionEvent("node added", NodeId: 6));
            concurrentBegin = _bridge.HandleCommandAsync(Control("begin_inclusion", strategy: "Default", flowId: "flow-3"), _cts.Token).AsTask();
            return ControllerAnswer(true);
        };

        var response = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");
        await concurrentBegin;

        response.ErrorCode.Should().Be(ZwaveErrorCodes.InclusionAlreadyRunning);
        _ws.ControlActions.Should().Equal("begin_inclusion", "stop_inclusion", "begin_inclusion");
        (await StatusAsync("flow-3")).Phase.Should().Be(ZwaveInclusionPhases.WaitingForDevice);
        (await ControlAsync("inclusion_status", flowId: "flow-2")).Success.Should().BeFalse();
    }

    [Theory]
    [InlineData("node added")]
    [InlineData("inclusion failed")]
    public async Task A_takeover_keeps_its_claim_when_the_old_bootstrap_finishes_while_it_begins(string outcome)
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        _time.Advance(TimeSpan.FromMinutes(5));
        _ws.StopInclusionResponder = () => Task.FromResult(ControllerAnswer(false));
        _ws.BeginInclusionResponder = async _ =>
        {
            await _ws.RaiseInclusionProgressAsync(new ZwaveJsInclusionEvent(outcome, NodeId: 6));
            return ControllerAnswer(true);
        };

        var response = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");

        response.Success.Should().BeTrue();
        (await StatusAsync("flow-2")).Phase.Should().Be(ZwaveInclusionPhases.WaitingForDevice,
            "the controller is including for the new flow, so the adapter must track it");
        (await ControlAsync("stop_inclusion", flowId: "flow-1")).Success.Should().BeFalse();
    }

    [Theory]
    [InlineData("flow-2")]
    [InlineData(null)]
    public async Task A_stop_that_lands_while_a_takeover_begins_leaves_the_adapter_idle(string? stopper)
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        _time.Advance(TimeSpan.FromMinutes(5));
        _ws.StopInclusionResponder = () => Task.FromResult(ControllerAnswer(false));
        var concurrentStop = Task.CompletedTask;
        _ws.BeginInclusionResponder = _ =>
        {
            concurrentStop = _bridge.HandleCommandAsync(Control("stop_inclusion", flowId: stopper), _cts.Token).AsTask();
            return Task.FromResult(ControllerAnswer(true));
        };

        var response = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");
        await concurrentStop;

        response.Success.Should().BeTrue();
        (await StatusAsync()).Phase.Should().Be(ZwaveInclusionPhases.Idle, "the stop already ended the new inclusion");
    }

    [Fact]
    public async Task A_session_drop_while_a_takeover_begins_keeps_the_failed_status()
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        _time.Advance(TimeSpan.FromMinutes(5));
        _ws.StopInclusionResponder = () => Task.FromResult(ControllerAnswer(false));
        _ws.BeginInclusionResponder = async _ =>
        {
            await _ws.RaiseDisconnectedAsync("closed");
            return ControllerAnswer(true);
        };

        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");

        (await StatusAsync()).Phase.Should().Be(ZwaveInclusionPhases.Failed);
    }

    [Fact]
    public async Task A_declined_takeover_keeps_a_bootstrap_request_that_arrived_while_it_began()
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        _time.Advance(TimeSpan.FromMinutes(5));
        _ws.StopInclusionResponder = () => Task.FromResult(ControllerAnswer(false));
        _ws.BeginInclusionResponder = async _ =>
        {
            await DriveToAsync(ZwaveInclusionPhases.GrantSecurityClasses);
            return ControllerAnswer(false);
        };

        var response = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");

        response.ErrorCode.Should().Be(ZwaveErrorCodes.InclusionAlreadyRunning);
        (await StatusAsync("flow-1")).Phase.Should().Be(ZwaveInclusionPhases.GrantSecurityClasses);
        (await ControlAsync("grant_security_classes", securityClasses: [1], flowId: "flow-1")).Success.Should().BeTrue();
    }

    [Fact]
    public async Task A_takeover_leaves_a_bootstrap_request_that_arrived_while_it_was_stopping()
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        _time.Advance(TimeSpan.FromMinutes(5));
        _ws.StopInclusionResponder = async () =>
        {
            await DriveToAsync(ZwaveInclusionPhases.GrantSecurityClasses);
            return ControllerAnswer(false);
        };

        var response = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");

        response.ErrorCode.Should().Be(ZwaveErrorCodes.InclusionAlreadyRunning);
        _ws.ControlActions.Should().Equal("begin_inclusion", "stop_inclusion");
        (await StatusAsync("flow-1")).Phase.Should().Be(ZwaveInclusionPhases.GrantSecurityClasses);
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("fails")]
    public async Task A_takeover_begin_that_errors_reports_the_error_and_keeps_the_old_inclusion(string failure)
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        _time.Advance(TimeSpan.FromMinutes(5));
        _ws.StopInclusionResponder = () => Task.FromResult(ControllerAnswer(false));
        _ws.BeginInclusionResponder = failure == "throws"
            ? _ => throw new InvalidOperationException("socket closed mid-begin")
            : _ => Task.FromResult(new ZwaveJsResultEnvelope("m", false, null, "zwave_error_201", "controller jammed"));

        var response = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");

        response.Success.Should().BeFalse();
        response.ErrorCode.Should().NotBe(ZwaveErrorCodes.InclusionAlreadyRunning);
        response.ErrorMessage.Should().Contain(failure == "throws" ? "socket closed mid-begin" : "controller jammed");
        (await StatusAsync("flow-1")).Phase.Should().Be(ZwaveInclusionPhases.WaitingForDevice);
    }

    private static ZwaveJsResultEnvelope ControllerAnswer(bool success) =>
        new("m", true, new System.Text.Json.Nodes.JsonObject { ["success"] = success }, null, null);

    [Theory]
    [InlineData("node added")]
    [InlineData("inclusion failed")]
    public async Task A_finished_inclusion_accepts_a_stop_from_any_flow(string outcome)
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        await _ws.RaiseInclusionProgressAsync(new ZwaveJsInclusionEvent(outcome, NodeId: 6));

        var response = await ControlAsync("stop_inclusion", flowId: "flow-2");

        response.Success.Should().BeTrue();
        _ws.LastControlAction.Should().Be("stop_inclusion");
    }

    private Task DriveToAsync(string phase) => phase switch
    {
        ZwaveInclusionPhases.GrantSecurityClasses => _ws.RaiseInclusionProgressAsync(
            new ZwaveJsInclusionEvent("grant security classes", RequestedSecurityClasses: [1], ClientSideAuth: false)),
        ZwaveInclusionPhases.ValidateDsk => _ws.RaiseInclusionProgressAsync(
            new ZwaveJsInclusionEvent("validate dsk and enter pin", Dsk: "-11111-22222")),
        _ => Task.CompletedTask,
    };

    private async Task<ZwaveInclusionStatus> StatusAsync(string? flowId = null)
    {
        var response = await ControlAsync("inclusion_status", flowId: flowId);
        response.Success.Should().BeTrue();
        return JsonSerializer.Deserialize<ZwaveInclusionStatus>(response.PayloadJson!)!;
    }

    private Task<AdapterCommandResponse> ControlAsync(
        string action, string? strategy = null, IReadOnlyList<int>? securityClasses = null, string? pin = null, string? flowId = null) =>
        _gateway.SendCommandAsync(Control(action, strategy, securityClasses, pin, flowId), _cts.Token);

    private static AdapterCommand Control(
        string action, string? strategy = null, IReadOnlyList<int>? securityClasses = null, string? pin = null, string? flowId = null)
    {
        var correlationId = Guid.NewGuid();
        var payload = JsonSerializer.Serialize(new ZwaveControlCommand(
            InstanceId, correlationId, action, null, strategy, securityClasses, ClientSideAuth: null, Pin: pin, FlowId: flowId));
        return new AdapterCommand(SessionBridge.ControlCommandKind, correlationId, payload);
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
