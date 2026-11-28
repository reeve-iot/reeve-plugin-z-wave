using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Reeve.Adapters.ZWave;

public sealed class HealthEndpointService : IHostedService
{
    private readonly ZwaveJsServerSupervisor _supervisor;
    private readonly IZwaveJsWebSocketClient _wsClient;
    private readonly ILogger<HealthEndpointService> _logger;
    private WebApplication? _app;

    public HealthEndpointService(
        ZwaveJsServerSupervisor supervisor,
        IZwaveJsWebSocketClient wsClient,
        ILogger<HealthEndpointService> logger)
    {
        _supervisor = supervisor;
        _wsClient = wsClient;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://+:8081");
        builder.Logging.ClearProviders();

        _app = builder.Build();

        _app.MapGet("/healthz", WriteHealthAsync);
        _app.MapGet("/readyz", WriteHealthAsync);

        _ = _app.RunAsync(cancellationToken);
        _logger.LogInformation("Health endpoint listening on http://+:8081/healthz");
        return Task.CompletedTask;
    }

    private Task WriteHealthAsync(HttpContext context)
    {
        if (!(_supervisor.IsHealthy && _wsClient.IsConnected))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return Task.CompletedTask;
        }

        return WriteHealthyAsync(context.Response, context.RequestAborted);
    }

    internal static Task WriteHealthyAsync(HttpResponse response, CancellationToken cancellationToken) =>
        response.WriteAsJsonAsync(
            new HealthStatusResponse("ok"), ZWaveAdapterJson.Default.HealthStatusResponse, cancellationToken: cancellationToken);

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_app is not null)
        {
            await _app.StopAsync(cancellationToken);
            await _app.DisposeAsync();
            _app = null;
        }
    }
}
