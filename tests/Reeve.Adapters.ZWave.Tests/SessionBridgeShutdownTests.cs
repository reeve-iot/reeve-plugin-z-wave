using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Adapters.ZWave.TestSupport;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public sealed class SessionBridgeShutdownTests
{
    [Fact]
    public async Task Stopping_ends_the_adapter_loop_before_the_zwave_js_session_is_torn_down()
    {
        var options = Options.Create(new ZWaveAdapterOptions
        {
            AdapterInstanceId = "test-adapter",
            GatewayUrl = "ws://mock-gateway.invalid/ws/workloads/test-adapter",
            WorkloadToken = "rwt_test",
            SpecHash = "sha256:" + new string('a', 64),
            AppVersion = "1.0.0",
        });
        var metrics = new ZWaveMetrics();
        await using var supervisor = new ZwaveJsServerSupervisor(
            options, new InertProcessFactory(), new AlwaysListeningProbe(),
            NullLogger<ZwaveJsServerSupervisor>.Instance, metrics);
        var ws = new FakeZwaveJsWebSocketClient { IsConnected = false };
        var gateway = new SessionTestGateway();
        var bridge = new SessionBridge(
            NullLogger<SessionBridge>.Instance, options, ws, supervisor, metrics,
            transportFactory: gateway, healthSource: new FakeHealthSource { IsHealthy = true });
        ws.Changed = gateway.Changed.Raise;
        bool? loopEndedAtTeardown = null;
        ws.OnDisconnect = () => loopEndedAtTeardown ??= bridge.ExecuteTask?.IsCompleted;

        await bridge.StartAsync(CancellationToken.None);
        await gateway.WaitUntilAsync(() => ws.ConnectCalls >= 1);
        await bridge.StopAsync(CancellationToken.None);

        loopEndedAtTeardown.Should().BeTrue(
            "the adapter loop must have stopped before the session is torn down, or it reconnects in the gap");
    }

    private sealed class AlwaysListeningProbe : IZwaveJsServerHealthProbe
    {
        public Task<bool> IsListeningAsync(int port, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private sealed class InertProcessFactory : IZwaveJsServerProcessFactory
    {
        public IZwaveJsServerProcess Create() => new InertProcess();
    }

    private sealed class InertProcess : IZwaveJsServerProcess
    {
        private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int? Id => 1;
        public bool IsRunning => !_exited.Task.IsCompleted;
        public string? FailureCause { get; init; }
        public Task<int> ExitedTask => _exited.Task;
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _exited.TrySetResult(0);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
