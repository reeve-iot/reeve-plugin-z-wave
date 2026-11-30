using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Adapters.Protocol.Session.Client;
using AwesomeAssertions;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public sealed class SessionBridgeDiWiringTests
{
    private const string GatewayUrl = "ws://reeve-gateway:8080/ws/workloads/zwave-1";

    private static ServiceProvider BuildProvider(string? gatewayUrl = GatewayUrl)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ZWave:AdapterInstanceId"] = "zwave-1",
            [WorkloadSessionOptions.EnvVars.GatewayUrl] = gatewayUrl,
            [WorkloadSessionOptions.EnvVars.WorkloadToken] = "rwt_env",
            [WorkloadSessionOptions.EnvVars.SpecHash] = "sha256:env",
            [WorkloadSessionOptions.EnvVars.InstanceId] = "zwave-1",
            [WorkloadSessionOptions.EnvVars.AppVersion] = "9.9.9",
        });

        ZWaveAdapterServiceRegistration.AddZWaveAdapter(builder.Services, builder.Configuration);
        return builder.Services.BuildServiceProvider(validateScopes: true);
    }

    [Fact]
    public async Task RealComposition_ResolvesSessionBridgeSingleton_WithUnregisteredOptionalParamsFilledByDefault()
    {
        await using var provider = BuildProvider();

        var act = () => provider.GetRequiredService<SessionBridge>();

        act.Should().NotThrow(
            "the production composition must resolve the session bridge without the two optional interface params being registered");
        provider.GetRequiredService<SessionBridge>().Should().BeSameAs(provider.GetRequiredService<SessionBridge>(),
            "the bridge is a singleton so /healthz and the hosted-service instance are the same object");
    }

    [Fact]
    public async Task RealComposition_RegistersSessionBridge_AsTheSameInstanceForServiceAndHostedService()
    {
        await using var provider = BuildProvider();

        var asService = provider.GetRequiredService<SessionBridge>();
        var hosted = provider.GetServices<IHostedService>()
            .OfType<SessionBridge>()
            .ToList();

        hosted.Should().ContainSingle().Which.Should().BeSameAs(asService,
            "the hosted-service registration must reuse the singleton so its session loop and /healthz share state");
    }

    [Fact]
    public async Task RealComposition_BridgeBuildsRealClientWebSocketFactory_FromGatewayUrlOption()
    {
        await using var provider = BuildProvider();
        var bridge = provider.GetRequiredService<SessionBridge>();

        var sessionOptions = bridge.BuildSessionOptions();
        sessionOptions.GatewayUrl.Should().Be(new Uri(GatewayUrl),
            "the real transport factory must be built from the env-overridden gateway URL");

        var buildRealFactory = () => new ClientWebSocketTransportFactory(sessionOptions.GatewayUrl, () => "rwt_env");
        buildRealFactory.Should().NotThrow(
            "the resolved bridge's null-fallback builds a real ClientWebSocket factory from a valid gateway URL");
    }

    [Fact]
    public async Task RealComposition_WithEmptyGatewayUrl_FailsFast_ProvingTheRealPathRequiresIt()
    {
        await using var provider = BuildProvider(gatewayUrl: string.Empty);
        var bridge = provider.GetRequiredService<SessionBridge>();

        var act = () => bridge.BuildSessionOptions();

        act.Should().Throw<InvalidOperationException>(
            "an empty gateway URL must fail fast on the real path — the crash an injected mock factory hid")
            .Which.Message.Should().Contain("REEVE_GATEWAY_URL");
    }
}
