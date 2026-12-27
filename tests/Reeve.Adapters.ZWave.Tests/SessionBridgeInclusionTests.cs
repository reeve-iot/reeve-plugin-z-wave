using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.Adapters.ZWave.TestSupport;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public sealed class SessionBridgeInclusionTests : IAsyncLifetime
{
    private const string InstanceId = "test-adapter";
    private static string Key(char digit) => new(digit, 32);

    private readonly FakeZwaveJsWebSocketClient _ws = new();
    private readonly SessionTestGateway _gateway = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-11-20T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private SessionBridge _bridge = null!;
    private WorkloadSessionClient _client = null!;
    private CancellationTokenSource _cts = null!;
    private Task _clientLoop = null!;

    public async ValueTask InitializeAsync()
    {
        _ws.Changed = _gateway.Changed.Raise;
        var options = Options.Create(new ZWaveAdapterOptions
        {
            AdapterInstanceId = InstanceId,
            NetworkKeyS0 = Key('a'),
            NetworkKeyS2Unauthenticated = Key('b'),
            NetworkKeyS2Authenticated = Key('c'),
            NetworkKeyS2AccessControl = Key('d'),
        });
        _bridge = new SessionBridge(
            NullLogger<SessionBridge>.Instance,
            options,
            _ws,
            new ZwaveJsServerSupervisor(options, Substitute.For<IZwaveJsServerProcessFactory>(), Substitute.For<IZwaveJsServerHealthProbe>(),
                NullLogger<ZwaveJsServerSupervisor>.Instance, new ZWaveMetrics()),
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
        _bridge.SetDiscoveryReadyForTest();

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
    public async Task An_inclusion_a_dropped_session_left_open_is_ended_on_the_next_connection()
    {
        await ControlAsync("begin_inclusion", strategy: "Default");
        _ws.IsConnected = false;
        await _ws.RaiseDisconnectedAsync("closed");

        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var loop = _bridge.RunAdapterLoopAsync(stopping.Token);
        await _gateway.WaitUntilAsync(() => _ws.ControlActions.Count >= 2, _cts.Token);
        await stopping.CancelAsync();
        await loop;

        _ws.ControlActions.Should().Equal("begin_inclusion", "stop_inclusion");
    }

    [Fact]
    public async Task A_begin_during_a_reconnect_is_refused_so_the_clean_up_cannot_end_the_new_inclusion()
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        _ws.IsConnected = false;
        await _ws.RaiseDisconnectedAsync("closed");
        AdapterCommandResponse? early = null;
        _ws.OnStartListening = async () => early = await HandleAsync(
            new ZwaveControlCommand(InstanceId, Guid.NewGuid(), "begin_inclusion", null, "Default", FlowId: "flow-2"));

        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var loop = _bridge.RunAdapterLoopAsync(stopping.Token);
        await _gateway.WaitUntilAsync(() => _gateway.Healths().Any(health => health.Status == AdapterStatus.Online), _cts.Token);
        var next = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");
        await stopping.CancelAsync();
        await loop;

        early!.ErrorCode.Should().Be(ZwaveErrorCodes.ZwaveJsServerNotReady);
        next.Success.Should().BeTrue();
        _ws.ControlActions.Should().Equal("begin_inclusion", "stop_inclusion", "begin_inclusion");
        (await StatusAsync("flow-2")).Phase.Should().Be(ZwaveInclusionPhases.WaitingForDevice);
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

    [Theory]
    [InlineData(29_999, false)]
    [InlineData(30_000, true)]
    public async Task An_inclusion_nobody_polls_ends_on_the_controller_after_thirty_seconds(int silentMs, bool ended)
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");

        _time.Advance(TimeSpan.FromMilliseconds(silentMs));

        if (!ended)
        {
            (await StatusAsync("flow-1")).Phase.Should().Be(ZwaveInclusionPhases.WaitingForDevice);
            _ws.ControlActions.Should().Equal("begin_inclusion");
            return;
        }
        await PhaseAsync(ZwaveInclusionPhases.Failed);
        _ws.ControlActions.Should().Equal("begin_inclusion", "stop_inclusion");
        (await StatusAsync("flow-1")).Message.Should().Contain("stopped waiting");
        (await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2")).Success.Should().BeTrue();
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("fails")]
    public async Task A_controller_that_could_not_be_stopped_is_stopped_again(string stop)
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        _ws.StopInclusionResponder = stop switch
        {
            "throws" => () => throw new TimeoutException("zwave-js did not answer"),
            _ => () => Task.FromResult(new ZwaveJsResultEnvelope("m", false, null, "socket_closed", "closed")),
        };

        (await ControlAsync("stop_inclusion", flowId: "flow-1")).Success.Should().BeFalse();
        (await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2")).ErrorCode.Should().Be(ZwaveErrorCodes.InclusionAlreadyRunning);
        _ws.StopInclusionResponder = null;
        _time.Advance(TimeSpan.FromSeconds(30));

        await PhaseAsync(ZwaveInclusionPhases.Failed);
        _ws.ControlActions.Should().Equal("begin_inclusion", "stop_inclusion", "stop_inclusion");
    }

    [Fact]
    public async Task A_begin_that_was_never_answered_is_stopped_on_the_controller()
    {
        _ws.BeginInclusionResponder = _ => throw new ZwaveJsProtocolException("no answer", ZwaveErrorCodes.CommandTimedOut);

        (await ControlAsync("begin_inclusion", strategy: "Default")).ErrorCode.Should().Be(ZwaveErrorCodes.CommandTimedOut);

        _ws.ControlActions.Should().Equal("begin_inclusion", "stop_inclusion");
    }

    [Theory]
    [InlineData(ZwaveInclusionPhases.WaitingForDevice, new string[0])]
    [InlineData(ZwaveInclusionPhases.GrantSecurityClasses, new[] { "controller.grant_security_classes" })]
    [InlineData(ZwaveInclusionPhases.ValidateDsk, new[] { "controller.validate_dsk_and_enter_pin" })]
    public async Task Stopping_the_adapter_ends_an_open_inclusion_before_the_connection_closes(string phase, string[] refusals)
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        await DriveToAsync(phase);
        string[]? sentBeforeDisconnect = null;
        _ws.OnDisconnect = () => sentBeforeDisconnect ??= [.. _ws.ControlActions];

        await StopBridgeAsync();

        sentBeforeDisconnect.Should().Equal("begin_inclusion", "stop_inclusion");
        _ws.SentCommands.Select(sent => sent.Command).Should().Equal(refusals);
    }

    [Fact]
    public async Task Stopping_the_adapter_without_an_inclusion_sends_the_controller_nothing()
    {
        await StopBridgeAsync();

        _ws.ControlActions.Should().BeEmpty();
    }

    private Task StopBridgeAsync() => _bridge.StopAsync(CancellationToken.None);

    [Fact]
    public async Task A_flow_that_keeps_polling_keeps_its_inclusion()
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        for (var i = 0; i < 10; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(29));
            (await StatusAsync("flow-1")).Phase.Should().Be(ZwaveInclusionPhases.WaitingForDevice);
        }

        var response = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");

        response.ErrorCode.Should().Be(ZwaveErrorCodes.InclusionAlreadyRunning);
        _ws.ControlActions.Should().Equal("begin_inclusion");
    }

    [Theory]
    [InlineData(ZwaveInclusionPhases.GrantSecurityClasses)]
    [InlineData(ZwaveInclusionPhases.ValidateDsk)]
    public async Task A_bootstrap_waiting_for_an_answer_is_left_to_zwave_js(string phase)
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        await DriveToAsync(phase);
        _time.Advance(TimeSpan.FromHours(1));

        var response = await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");

        response.ErrorCode.Should().Be(ZwaveErrorCodes.InclusionAlreadyRunning);
        (await StatusAsync()).Phase.Should().Be(phase);
        _ws.ControlActions.Should().Equal("begin_inclusion");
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

        _time.Advance(TimeSpan.FromSeconds(29));
        (await StatusAsync()).Phase.Should().Be(ZwaveInclusionPhases.WaitingForDevice);
        _ws.ControlActions.Should().Equal("begin_inclusion");
    }

    [Fact]
    public async Task A_flow_can_neither_read_nor_answer_the_inclusion_of_another_flow()
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-2");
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
        _time.Advance(TimeSpan.FromSeconds(10));

        await PhaseAsync(ZwaveInclusionPhases.Failed);
        _ws.ControlActions.Should().Equal("begin_inclusion", "stop_inclusion");
    }

    [Fact]
    public async Task A_device_that_joins_while_its_silent_inclusion_is_ended_keeps_its_bootstrap()
    {
        await ControlAsync("begin_inclusion", strategy: "Default", flowId: "flow-1");
        _ws.StopInclusionResponder = async () =>
        {
            await DriveToAsync(ZwaveInclusionPhases.GrantSecurityClasses);
            return ControllerAnswer(false);
        };

        _time.Advance(TimeSpan.FromSeconds(30));
        await PhaseAsync(ZwaveInclusionPhases.GrantSecurityClasses);

        (await ControlAsync("grant_security_classes", securityClasses: [1], flowId: "flow-1")).Success.Should().BeTrue();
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

    private async Task PhaseAsync(string phase)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while ((await StatusAsync()).Phase != phase) deadline.Token.ThrowIfCancellationRequested();
    }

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
}
