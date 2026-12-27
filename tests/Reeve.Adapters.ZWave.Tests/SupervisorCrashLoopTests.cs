using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Adapters.ZWave.TestSupport;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public class SupervisorCrashLoopTests
{
    [Fact]
    public async Task Supervisor_RestartsProcessOnExit()
    {
        var options = new ZWaveAdapterOptions
        {
            Supervisor = new ZWaveAdapterOptions.SupervisorOptions
            {
                BackoffInitialSeconds = 0.1,
                BackoffMaxSeconds = 1,
                SubprocessReadyTimeoutSeconds = 5
            }
        };

        var mockProcess = Substitute.For<IZwaveJsServerProcess>();
        mockProcess.IsRunning.Returns(true);
        mockProcess.ExitedTask.Returns(Task.FromResult(1));

        var created = new ChangeSignal();
        var mockFactory = Substitute.For<IZwaveJsServerProcessFactory>();
        mockFactory.Create().Returns(_ =>
        {
            created.Raise();
            return mockProcess;
        });

        var mockProbe = Substitute.For<IZwaveJsServerHealthProbe>();
        mockProbe.IsListeningAsync(Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(x => Task.FromResult(true));

        var mockLogger = Substitute.For<ILogger<ZwaveJsServerSupervisor>>();
        var metrics = new ZWaveMetrics();

        var supervisor = new ZwaveJsServerSupervisor(
            Microsoft.Extensions.Options.Options.Create(options),
            mockFactory,
            mockProbe,
            mockLogger,
            metrics);

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        try
        {
            await supervisor.StartAsync(cts.Token);
            await created.UntilAsync(() => mockFactory.ReceivedCalls().Count() >= 2, "a second start of the server");
        }
        finally
        {
            await supervisor.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Supervisor_RecordsCrashes()
    {
        var options = new ZWaveAdapterOptions
        {
            Supervisor = new ZWaveAdapterOptions.SupervisorOptions
            {
                BackoffInitialSeconds = 0.01,
                BackoffMaxSeconds = 0.05,
                SubprocessReadyTimeoutSeconds = 1,
                CrashLoopWindowSeconds = 60,
                CrashLoopMaxCrashes = 3
            }
        };

        var mockProcess = Substitute.For<IZwaveJsServerProcess>();
        mockProcess.IsRunning.Returns(false);
        mockProcess.ExitedTask.Returns(Task.FromResult(1));

        var created = new ChangeSignal();
        var mockFactory = Substitute.For<IZwaveJsServerProcessFactory>();
        mockFactory.Create().Returns(_ =>
        {
            created.Raise();
            return mockProcess;
        });

        var mockProbe = Substitute.For<IZwaveJsServerHealthProbe>();
        mockProbe.IsListeningAsync(Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(x => Task.FromResult(false));

        var mockLogger = Substitute.For<ILogger<ZwaveJsServerSupervisor>>();
        var metrics = new ZWaveMetrics();

        var supervisor = new ZwaveJsServerSupervisor(
            Microsoft.Extensions.Options.Options.Create(options),
            mockFactory,
            mockProbe,
            mockLogger,
            metrics);

        try
        {
            await supervisor.StartAsync(CancellationToken.None);
            await created.UntilAsync(() => supervisor.RestartCount > 0, "a counted start of the server");
        }
        finally
        {
            await supervisor.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void Supervisor_ExponentialBackoffIncludesJitter()
    {
        var options = new ZWaveAdapterOptions
        {
            Supervisor = new ZWaveAdapterOptions.SupervisorOptions
            {
                BackoffInitialSeconds = 1.0,
                BackoffMaxSeconds = 30
            }
        };

        var mockFactory = Substitute.For<IZwaveJsServerProcessFactory>();
        var mockProbe = Substitute.For<IZwaveJsServerHealthProbe>();
        var mockLogger = Substitute.For<ILogger<ZwaveJsServerSupervisor>>();
        var metrics = new ZWaveMetrics();

        var supervisor = new ZwaveJsServerSupervisor(
            Microsoft.Extensions.Options.Options.Create(options),
            mockFactory,
            mockProbe,
            mockLogger,
            metrics);

        var backoffs = new List<TimeSpan>();
        for (int i = 1; i <= 5; i++)
        {
            var method = supervisor.GetType().GetMethod(
                "ComputeBackoff",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var backoff = (TimeSpan)method!.Invoke(supervisor, new object[] { i })!;
            backoffs.Add(backoff);
        }

        Assert.Equal(5, backoffs.Count);
        Assert.True(backoffs[0].TotalSeconds >= 1.0 && backoffs[0].TotalSeconds <= 1.1);
        Assert.True(backoffs[1].TotalSeconds >= 2.0 && backoffs[1].TotalSeconds <= 2.2);
        var hasDifferences = backoffs.Zip(backoffs.Skip(1)).Any(p => p.First != p.Second);
        Assert.True(hasDifferences, "Backoffs should differ due to jitter");
    }
}
