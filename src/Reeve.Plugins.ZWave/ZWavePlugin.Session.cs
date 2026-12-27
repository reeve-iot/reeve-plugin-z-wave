using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.ZWave;

public sealed partial class ZWavePlugin
{
    internal static readonly TimeSpan SessionCheckInterval = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _sessionWatchStopping = new();
    private Task _sessionWatch = Task.CompletedTask;
    private volatile WorkloadSessionOwnership _session = WorkloadSessionOwnership.Unknown;

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    private void StartWatchingSession()
    {
        if (_commandSender is null) return;
        _sessionWatch = WatchSessionAsync(_commandSender, _sessionWatchStopping.Token);
    }

    private async Task StopWatchingSessionAsync()
    {
        await _sessionWatchStopping.CancelAsync();
        await _sessionWatch;
    }

    private async Task WatchSessionAsync(IWorkloadCommandSender sender, CancellationToken stopping)
    {
        try
        {
            while (true)
            {
                await ReadSessionAsync(sender, stopping);
                await Task.Delay(SessionCheckInterval, Time, stopping);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    private async Task ReadSessionAsync(IWorkloadCommandSender sender, CancellationToken stopping)
    {
        try
        {
            _session = await sender.GetSessionOwnershipAsync(AdapterWorkloadId, stopping);
        }
        catch (Exception ex) when (!stopping.IsCancellationRequested)
        {
            _session = WorkloadSessionOwnership.Unknown;
            _logger.LogDebug(ex, "[ZWave:{InstanceId}] could not read who holds the adapter session", _instanceId);
        }
    }

    private void RecordSession(WorkloadCommandAwaitOutcome outcome)
    {
        if (outcome == WorkloadCommandAwaitOutcome.NoSession) _session = WorkloadSessionOwnership.NoSession;
        if (outcome == WorkloadCommandAwaitOutcome.NoTarget) _session = WorkloadSessionOwnership.NoTarget;
    }
}
