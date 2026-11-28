using System.Diagnostics.Metrics;

namespace Reeve.Adapters.ZWave;

public sealed class ZWaveMetrics : IDisposable
{
    public const string MeterName = "Reeve.Adapters.ZWave";

    private readonly Meter _meter;

    public Counter<long> ReconnectAttempts { get; }
    public Counter<long> SubprocessRestarts { get; }
    public Counter<long> CommandsSent { get; }
    public Counter<long> ValueUpdatesPublished { get; }
    public Counter<long> InclusionEventsPublished { get; }
    public Counter<long> NetworkKeyAccessRejections { get; }

    public ZWaveMetrics()
    {
        _meter = new Meter(MeterName);

        ReconnectAttempts = _meter.CreateCounter<long>(
            "reeve_zwave_reconnect_attempts_total",
            description: "Number of WebSocket connections established to zwave-js-server, the first included.");

        SubprocessRestarts = _meter.CreateCounter<long>(
            "reeve_zwave_subprocess_restarts_total",
            description: "Number of times the supervisor started the zwave-js-server subprocess, the first start included.");

        CommandsSent = _meter.CreateCounter<long>(
            "reeve_zwave_commands_sent_total",
            description: "Number of WebSocket commands sent to zwave-js-server.");

        ValueUpdatesPublished = _meter.CreateCounter<long>(
            "reeve_zwave_value_updates_published_total",
            description: "Number of node value updates published to Reeve over the workload session.");

        InclusionEventsPublished = _meter.CreateCounter<long>(
            "reeve_zwave_inclusion_events_published_total",
            description: "Number of nodes added by an inclusion and published to Reeve over the workload session.");

        NetworkKeyAccessRejections = _meter.CreateCounter<long>(
            "reeve_zwave_s2_disabled_rejections_total",
            description: "Number of secure begin_inclusion requests rejected because the network keys are not configured.");
    }

    public void Dispose() => _meter.Dispose();
}
