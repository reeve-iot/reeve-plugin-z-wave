using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public sealed class SessionOptionsFailFastTests
{
    private static SessionBridge Bridge(ZWaveAdapterOptions options) => new(
        NullLogger<SessionBridge>.Instance,
        Options.Create(options),
        new FakeZwaveJsWebSocketClient(),
        supervisor: null!,
        metrics: new ZWaveMetrics(),
        transportFactory: null,
        healthSource: new FakeHealthSource());

    [Fact]
    public void BuildSessionOptions_MissingGatewayUrl_FailsFast_WithAClearError()
    {
        var bridge = Bridge(new ZWaveAdapterOptions { AdapterInstanceId = "z", GatewayUrl = "" });

        var act = () => bridge.BuildSessionOptions();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*REEVE_GATEWAY_URL*", because: "an unset gateway url must be a loud config error, not a silent ws://invalid loop");
    }

    [Fact]
    public void BuildSessionOptions_NonWsScheme_FailsFast()
    {
        var bridge = Bridge(new ZWaveAdapterOptions { AdapterInstanceId = "z", GatewayUrl = "http://gw/ws" });

        var act = () => bridge.BuildSessionOptions();

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void BuildSessionOptions_ValidWsUrl_BuildsOptions()
    {
        var bridge = Bridge(new ZWaveAdapterOptions
        {
            AdapterInstanceId = "z",
            GatewayUrl = "wss://gw.example/ws/workloads/z",
            WorkloadToken = "rwt_x"
        });

        var options = bridge.BuildSessionOptions();

        options.GatewayUrl.Should().Be(new Uri("wss://gw.example/ws/workloads/z"));
        options.InstanceId.Should().Be("z");
    }
}
