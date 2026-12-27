using System.Text.Json;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;

namespace Reeve.Plugins.ZWave;

internal sealed record InclusionControl(
    string Action,
    string? Strategy = null,
    IReadOnlyList<int>? SecurityClasses = null,
    bool? ClientSideAuth = null,
    string? Pin = null,
    string? FlowId = null);

internal sealed record InclusionReply(bool Success, string? ErrorCode, string Message, ZwaveInclusionStatus? Status);

public sealed partial class ZWavePlugin : IInstanceActionFlowProvider
{
    public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows => [new ZWaveIncludeDeviceActionFlow(this)];

    internal async Task<InclusionReply> SendInclusionControlAndAwaitAsync(
        InclusionControl control, TimeSpan timeout, CancellationToken ct)
    {
        if (_commandSender is null)
        {
            return new InclusionReply(false, "command_facade_unavailable",
                "The workloads.command facade is not available (permission not granted).", null);
        }

        var correlationId = Guid.NewGuid();
        var command = new AdapterCommand(ZwaveCommandKinds.Control, correlationId,
            JsonSerializer.Serialize(ToControlCommand(control, correlationId), ZWavePluginJson.Default.ZwaveControlCommand));
        var result = await _commandSender.SendAdapterCommandAndAwaitAsync(AdapterWorkloadId, command, timeout, ct);
        RecordSession(result.Outcome);

        if (result.Outcome != WorkloadCommandAwaitOutcome.Completed || result.Response is null)
        {
            return new InclusionReply(false, "adapter_unavailable", DescribeAwaitOutcome(result.Outcome), null);
        }
        if (!result.Response.Success)
        {
            return new InclusionReply(false, result.Response.ErrorCode,
                DescribeRefusal(result.Response), null);
        }

        var status = string.IsNullOrWhiteSpace(result.Response.PayloadJson)
            ? null
            : JsonSerializer.Deserialize(result.Response.PayloadJson, ZWavePluginJson.Default.ZwaveInclusionStatus);
        return new InclusionReply(true, null, string.Empty, status);
    }

    private ZwaveControlCommand ToControlCommand(InclusionControl control, Guid correlationId) =>
        new(_adapterInstanceId, correlationId, control.Action, null, control.Strategy,
            control.SecurityClasses, control.ClientSideAuth, control.Pin, control.FlowId);

    private static string DescribeAwaitOutcome(WorkloadCommandAwaitOutcome outcome) => outcome switch
    {
        WorkloadCommandAwaitOutcome.NoTarget => "No Z-Wave adapter workload is deployed for this plugin instance.",
        WorkloadCommandAwaitOutcome.NoSession =>
            "The Z-Wave adapter has no session with Reeve. It is offline or still starting. If the session ended just now, the command may still have been carried out.",
        WorkloadCommandAwaitOutcome.Timeout => $"The Z-Wave adapter did not answer in time, {MayHaveHappened}",
        _ => $"The Z-Wave adapter session faulted while delivering the request, {MayHaveHappened}",
    };

    private const string MayHaveHappened = "so the command may still have been carried out.";

    private static string DescribeRefusal(AdapterCommandResponse response) =>
        string.IsNullOrWhiteSpace(response.ErrorMessage)
            ? $"The Z-Wave adapter refused the command ({response.ErrorCode ?? "no error code"})."
            : response.ErrorMessage;
}
