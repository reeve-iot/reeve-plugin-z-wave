using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Adapters.ZWave;

var builder = Host.CreateApplicationBuilder(args);

ZWaveAdapterServiceRegistration.AddZWaveAdapter(builder.Services, builder.Configuration);

var host = builder.Build();

{
    var logger = host.Services.GetRequiredService<ILogger<Program>>();
    var options = host.Services.GetRequiredService<IOptions<ZWaveAdapterOptions>>().Value;
    if (options.NetworkKeyError is { } networkKeyError)
    {
        logger.LogError("Z-Wave network keys refused, zwave-js-server is not started: {Reason}", networkKeyError);
    }
    else if (!options.NetworkKeysConfigured)
    {
        logger.LogWarning("s2_inclusion_disabled — no Z-Wave network keys configured; secure inclusion will be rejected");
    }
    logger.LogInformation(
        "Z-Wave adapter starting instance={InstanceId} serial_port={SerialPort} network_keys_configured={KeysConfigured}",
        options.EffectiveInstanceId, options.SerialPort, options.NetworkKeysConfigured);

    KeyHashRotationCheck.Check(options, logger);
}

await host.RunAsync();
