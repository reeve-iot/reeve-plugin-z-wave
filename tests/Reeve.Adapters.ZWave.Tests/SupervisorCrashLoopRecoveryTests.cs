using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public sealed class SupervisorCrashLoopRecoveryTests
{
    [Fact]
    public async Task A_crash_loop_clears_once_the_server_stays_up_past_the_window()
    {
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-11-19T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var factory = new ScriptedProcessFactory(crashingStarts: 3);
        var options = new ZWaveAdapterOptions
        {
            Supervisor = new ZWaveAdapterOptions.SupervisorOptions
            {
                BackoffInitialSeconds = 0.01,
                BackoffMaxSeconds = 0.02,
                SubprocessReadyTimeoutSeconds = 5,
                CrashLoopWindowSeconds = 60,
                CrashLoopMaxCrashes = 3,
            },
        };
        await using var supervisor = new ZwaveJsServerSupervisor(
            Options.Create(options), factory, new AlwaysListeningProbe(),
            NullLogger<ZwaveJsServerSupervisor>.Instance, new ZWaveMetrics(), time);

        await supervisor.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => factory.Started >= 4 && factory.LastIsRunning);

        supervisor.IsCrashLooping.Should().BeTrue("three exits within the window are a crash loop");
        supervisor.IsHealthy.Should().BeFalse();

        time.Advance(TimeSpan.FromSeconds(61));

        supervisor.IsCrashLooping.Should().BeFalse("the crashes have aged out of the window while the server stayed up");
        supervisor.IsHealthy.Should().BeTrue("a recovered server must let the adapter reconnect without a manual restart");
    }

    [Fact]
    public async Task A_server_that_keeps_exiting_before_it_becomes_ready_is_a_crash_loop()
    {
        var factory = new ScriptedProcessFactory(crashingStarts: int.MaxValue);
        var options = new ZWaveAdapterOptions
        {
            Supervisor = new ZWaveAdapterOptions.SupervisorOptions
            {
                BackoffInitialSeconds = 0.01,
                BackoffMaxSeconds = 0.02,
                SubprocessReadyTimeoutSeconds = 5,
                CrashLoopWindowSeconds = 60,
                CrashLoopMaxCrashes = 3,
            },
        };
        await using var supervisor = new ZwaveJsServerSupervisor(
            Options.Create(options), factory, new NeverListeningProbe(),
            NullLogger<ZwaveJsServerSupervisor>.Instance, new ZWaveMetrics());

        await supervisor.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => factory.Started >= 4);

        supervisor.IsCrashLooping.Should().BeTrue("a server that dies before it listens, for example on a serial port it cannot open, failed to start");
        supervisor.IsHealthy.Should().BeFalse();
        supervisor.LastError.Should().Be("subprocess_did_not_become_ready");
    }

    [Fact]
    public async Task The_ready_timeout_runs_on_the_supervisor_clock()
    {
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-11-19T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var factory = new ScriptedProcessFactory(crashingStarts: 0);
        var probe = new NeverListeningProbe();
        var options = new ZWaveAdapterOptions
        {
            Supervisor = new ZWaveAdapterOptions.SupervisorOptions
            {
                BackoffInitialSeconds = 0.01,
                BackoffMaxSeconds = 0.02,
                SubprocessReadyTimeoutSeconds = 3600,
            },
        };
        await using var supervisor = new ZwaveJsServerSupervisor(
            Options.Create(options), factory, probe,
            NullLogger<ZwaveJsServerSupervisor>.Instance, new ZWaveMetrics(), time);

        await supervisor.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => probe.Calls >= 1);
        time.Advance(TimeSpan.FromHours(2));

        await WaitUntilAsync(() => factory.Started >= 2);
        factory.Processes[0].Disposed.Should().BeTrue("a server that never became ready is stopped before the restart");
    }

    [Fact]
    public async Task A_server_that_fails_to_start_is_disposed_before_the_restart()
    {
        var factory = new ScriptedProcessFactory(crashingStarts: 0, throwingStarts: 1);
        var options = new ZWaveAdapterOptions
        {
            Supervisor = new ZWaveAdapterOptions.SupervisorOptions
            {
                BackoffInitialSeconds = 0.01,
                BackoffMaxSeconds = 0.02,
                SubprocessReadyTimeoutSeconds = 5,
            },
        };
        await using var supervisor = new ZwaveJsServerSupervisor(
            Options.Create(options), factory, new AlwaysListeningProbe(),
            NullLogger<ZwaveJsServerSupervisor>.Instance, new ZWaveMetrics());

        await supervisor.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => factory.Started >= 2 && factory.LastIsRunning);

        factory.Processes[0].Disposed.Should().BeTrue("the failed process must not be leaked when the supervisor starts the next one");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met");
            await Task.Delay(10);
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class NeverListeningProbe : IZwaveJsServerHealthProbe
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public Task<bool> IsListeningAsync(int port, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(false);
        }
    }

    private sealed class AlwaysListeningProbe : IZwaveJsServerHealthProbe
    {
        public Task<bool> IsListeningAsync(int port, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private sealed class ScriptedProcessFactory(int crashingStarts, int throwingStarts = 0) : IZwaveJsServerProcessFactory
    {
        private ScriptedProcess? _last;
        public int Started { get; private set; }
        public bool LastIsRunning => _last?.IsRunning == true;
        public List<ScriptedProcess> Processes { get; } = [];

        public IZwaveJsServerProcess Create()
        {
            Started++;
            _last = new ScriptedProcess(exitsAtOnce: Started <= crashingStarts, throwsOnStart: Started <= throwingStarts);
            Processes.Add(_last);
            return _last;
        }
    }

    private sealed class ScriptedProcess(bool exitsAtOnce, bool throwsOnStart = false) : IZwaveJsServerProcess
    {
        public bool Disposed { get; private set; }
        private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int? Id => 1;
        public bool IsRunning => !_exited.Task.IsCompleted;
        public Task<int> ExitedTask => _exited.Task;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (throwsOnStart) throw new InvalidOperationException("node could not be spawned");
            if (exitsAtOnce) _exited.TrySetResult(1);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _exited.TrySetResult(137);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
