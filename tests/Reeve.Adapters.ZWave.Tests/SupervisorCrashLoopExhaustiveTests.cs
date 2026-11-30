using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public sealed class SupervisorCrashLoopExhaustiveTests
{
    private static ZwaveJsServerSupervisor BuildSupervisor(
        ZWaveAdapterOptions.SupervisorOptions supervisorOpts,
        IZwaveJsServerProcessFactory factory,
        IZwaveJsServerHealthProbe probe)
    {
        var options = new ZWaveAdapterOptions { Supervisor = supervisorOpts };
        var logger = Substitute.For<ILogger<ZwaveJsServerSupervisor>>();
        var metrics = new ZWaveMetrics();
        return new ZwaveJsServerSupervisor(
            Options.Create(options),
            factory,
            probe,
            logger,
            metrics);
    }

    [Fact]
    public void ThreeCrashesInWindow_SetsIsCrashLoopingTrue_AndIsHealthyFalse()
    {
        var supervisorOpts = new ZWaveAdapterOptions.SupervisorOptions
        {
            BackoffInitialSeconds = 0.02,
            BackoffMaxSeconds = 0.05,
            SubprocessReadyTimeoutSeconds = 0.5,
            CrashLoopWindowSeconds = 60,
            CrashLoopMaxCrashes = 3
        };

        var supervisor = BuildSupervisor(
            supervisorOpts,
            Substitute.For<IZwaveJsServerProcessFactory>(),
            Substitute.For<IZwaveJsServerHealthProbe>());

        var recordCrash = typeof(ZwaveJsServerSupervisor)
            .GetMethod("RecordCrash", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        recordCrash.Invoke(supervisor, null);
        recordCrash.Invoke(supervisor, null);
        recordCrash.Invoke(supervisor, null);

        supervisor.IsCrashLooping.Should().BeTrue("3 crashes within window must flip IsCrashLooping");
        supervisor.IsHealthy.Should().BeFalse("IsCrashLooping suppresses IsHealthy");
    }

    [Fact]
    public void ExponentialBackoff_ConsecutiveDurationsDiffer_DueToJitter()
    {
        var supervisorOpts = new ZWaveAdapterOptions.SupervisorOptions
        {
            BackoffInitialSeconds = 1.0,
            BackoffMaxSeconds = 30
        };
        var factory = Substitute.For<IZwaveJsServerProcessFactory>();
        var probe = Substitute.For<IZwaveJsServerHealthProbe>();
        var supervisor = BuildSupervisor(supervisorOpts, factory, probe);

        var computeBackoff = typeof(ZwaveJsServerSupervisor)
            .GetMethod("ComputeBackoff", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        var backoffs = Enumerable.Range(1, 6)
            .Select(i => (TimeSpan)computeBackoff.Invoke(supervisor, new object[] { i })!)
            .ToList();

        backoffs[1].TotalSeconds.Should().BeGreaterThan(backoffs[0].TotalSeconds,
            "attempt 2 has a larger base than attempt 1");
        backoffs[2].TotalSeconds.Should().BeGreaterThan(backoffs[1].TotalSeconds,
            "attempt 3 has a larger base than attempt 2");
        backoffs[3].TotalSeconds.Should().BeGreaterThan(backoffs[2].TotalSeconds,
            "attempt 4 has a larger base than attempt 3");

        var samples = Enumerable.Range(0, 10)
            .Select(_ => (TimeSpan)computeBackoff.Invoke(supervisor, new object[] { 2 })!)
            .ToList();
        var allIdentical = samples.All(s => s == samples[0]);
        allIdentical.Should().BeFalse("jitter must produce distinct durations across repeated calls");
    }

    [Fact]
    public void ExponentialBackoff_RespectsMaxCap()
    {
        var supervisorOpts = new ZWaveAdapterOptions.SupervisorOptions
        {
            BackoffInitialSeconds = 1.0,
            BackoffMaxSeconds = 5.0
        };
        var supervisor = BuildSupervisor(
            supervisorOpts,
            Substitute.For<IZwaveJsServerProcessFactory>(),
            Substitute.For<IZwaveJsServerHealthProbe>());

        var computeBackoff = typeof(ZwaveJsServerSupervisor)
            .GetMethod("ComputeBackoff", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        var backoff = (TimeSpan)computeBackoff.Invoke(supervisor, new object[] { 10 })!;

        backoff.TotalSeconds.Should().BeLessThanOrEqualTo(5.5,
            "jitter is at most 10 % of the max cap");
        backoff.TotalSeconds.Should().BeGreaterThanOrEqualTo(5.0,
            "at cap, base is exactly BackoffMaxSeconds");
    }

    [Fact]
    public void IsHealthy_IsFalse_WhenNoProcessStartedYet()
    {
        var supervisor = BuildSupervisor(
            new ZWaveAdapterOptions.SupervisorOptions(),
            Substitute.For<IZwaveJsServerProcessFactory>(),
            Substitute.For<IZwaveJsServerHealthProbe>());

        supervisor.IsHealthy.Should().BeFalse("supervisor reports unhealthy when never started");
    }
}
