using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Protocol.Session.Client;

namespace Reeve.Adapters.ZWave;

public static class ZWaveAdapterServiceRegistration
{
    public static IServiceCollection AddZWaveAdapter(IServiceCollection services, IConfiguration configuration)
    {
        services.AddMetrics();

        services.Configure<ZWaveAdapterOptions>(options =>
        {
            configuration.GetSection("ZWave").Bind(options);

            options.GatewayUrl = configuration[WorkloadSessionOptions.EnvVars.GatewayUrl] ?? options.GatewayUrl;
            options.WorkloadToken = configuration[WorkloadSessionOptions.EnvVars.WorkloadToken] ?? options.WorkloadToken;
            options.SpecHash = configuration[WorkloadSessionOptions.EnvVars.SpecHash] ?? options.SpecHash;
            options.InstanceId = configuration[WorkloadSessionOptions.EnvVars.InstanceId] ?? options.InstanceId;
            options.AppVersion = configuration[WorkloadSessionOptions.EnvVars.AppVersion] ?? options.AppVersion;
            options.ApiSchema = configuration[WorkloadSessionOptions.EnvVars.ApiSchema] ?? options.ApiSchema;
        });

        services.AddSingleton<ZWaveMetrics>();
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<ZWaveAdapterOptions>>().Value);

        services.AddSingleton<IZwaveJsServerProcessFactory, DefaultZwaveJsServerProcessFactory>();
        services.AddSingleton<IZwaveJsServerHealthProbe, TcpZwaveJsServerHealthProbe>();
        services.AddSingleton<ZwaveJsServerSupervisor>();
        services.AddSingleton<IZwaveJsWebSocketClient, ZwaveJsWebSocketClient>();

        services.AddSingleton<SessionBridge>();
        services.AddHostedService(sp => sp.GetRequiredService<SessionBridge>());

        services.AddSingleton<HealthEndpointService>();
        services.AddHostedService(sp => sp.GetRequiredService<HealthEndpointService>());

        return services;
    }
}
