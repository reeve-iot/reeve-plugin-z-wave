using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Plugins.ZWave;

public sealed partial class ZWaveIncludeDeviceActionFlow : IInstanceActionFlow
{
    internal const string StepStart = "include-start";
    internal const string StepWait = "include-wait";
    internal const string StepGrant = "include-grant";
    internal const string StepPin = "include-pin";
    internal const string FieldStrategy = "Strategy";
    internal const string FieldPin = "Pin";
    internal const int PollIntervalMs = 1000;

    private readonly ZWavePlugin _plugin;

    public ZWaveIncludeDeviceActionFlow(ZWavePlugin plugin) => _plugin = plugin;

    public string ActionId => "include-device";

    public string Label => "Add a Z-Wave device";

    public ConfigFlowStep StartStep => ConfigFlowStep.Form(
        StepStart,
        "Add a Z-Wave device",
        [
            new PluginConfigField(
                FieldStrategy,
                "Security",
                PluginConfigFieldType.Select,
                Required: true,
                Sensitive: false,
                DefaultValue: nameof(ZwaveInclusionStrategy.Default),
                Description: "Secure inclusion uses S2 when the device supports it and S0 only for devices that need it. It needs the four network keys on the adapter.")
            {
                Options =
                [
                    new PluginConfigFieldOption(nameof(ZwaveInclusionStrategy.Default), "Secure (recommended)"),
                    new PluginConfigFieldOption(nameof(ZwaveInclusionStrategy.Insecure), "Insecure"),
                ],
            },
        ],
        description: "The controller opens inclusion when you continue. Then put the device into inclusion mode as its manual describes.");

    public async Task<ConfigFlowResult> SubmitAsync(
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        InstanceActionContext context,
        CancellationToken cancellationToken) => stepId switch
    {
        StepStart => await BeginAsync(answers, context, cancellationToken),
        StepWait => await PollAsync(context.FlowId, cancellationToken),
        StepGrant => await GrantAsync(answers, context.FlowId, cancellationToken),
        StepPin => await EnterPinAsync(answers, context.FlowId, cancellationToken),
        _ => new ConfigFlowResult.Error($"Unknown action flow step '{stepId}'."),
    };

    public async ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken) =>
        await StopInclusionAsync(flowId, cancellationToken);

    private Task<InclusionReply> StopInclusionAsync(string flowId, CancellationToken ct) =>
        _plugin.SendInclusionControlAndAwaitAsync(new InclusionControl("stop_inclusion", FlowId: flowId), ZWavePlugin.AdapterReplyTimeout, ct);

    private async Task<ConfigFlowResult> BeginAsync(
        IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken ct)
    {
        var strategy = answers.TryGetValue(FieldStrategy, out var raw) ? raw?.ToString() : null;
        if (!Enum.TryParse<ZwaveInclusionStrategy>(strategy, ignoreCase: false, out var parsed) ||
            parsed is not (ZwaveInclusionStrategy.Default or ZwaveInclusionStrategy.Insecure))
        {
            return new ConfigFlowResult.Retry("Choose secure or insecure inclusion.");
        }

        var reply = await _plugin.SendInclusionControlAndAwaitAsync(new InclusionControl("begin_inclusion", Strategy: strategy, FlowId: context.FlowId), ZWavePlugin.AdapterReplyTimeout, ct);
        await context.HostServices.AuditSink.WriteAsync(
            "plugin.zwave.begin_inclusion",
            "Plugin",
            actorUserId: context.UserId,
            metadata: new { strategy, adapterInstanceId = _plugin.AdapterInstanceId, success = reply.Success, reply.ErrorCode },
            cancellationToken: ct);
        if (!reply.Success)
        {
            return reply.ErrorCode == ZwaveErrorCodes.S2InclusionDisabled
                ? new ConfigFlowResult.Retry("Secure inclusion needs all four network keys on the adapter. Configure them, or choose insecure inclusion.")
                : await AbandonAsync(reply.Message, context.FlowId, ct);
        }

        return new ConfigFlowResult.NextStep(WaitStep());
    }

    private async Task<ConfigFlowResult> PollAsync(string flowId, CancellationToken ct)
    {
        var reply = await _plugin.SendInclusionControlAndAwaitAsync(new InclusionControl("inclusion_status", FlowId: flowId), ZWavePlugin.AdapterReplyTimeout, ct);
        if (!reply.Success || reply.Status is null)
        {
            return await AbandonAsync(reply.Message, flowId, ct);
        }

        var status = reply.Status;
        return status.Phase switch
        {
            ZwaveInclusionPhases.WaitingForDevice => new ConfigFlowResult.Poll(StepWait, PollIntervalMs),
            ZwaveInclusionPhases.GrantSecurityClasses => new ConfigFlowResult.NextStep(GrantStep(status.RequestedSecurityClasses ?? [])),
            ZwaveInclusionPhases.ValidateDsk => new ConfigFlowResult.NextStep(PinStep(status.Dsk)),
            ZwaveInclusionPhases.Included => Included(status),
            ZwaveInclusionPhases.Failed => await AbandonAsync(status.Message ?? "The controller could not include the device.", flowId, ct),
            _ => await AbandonAsync("Inclusion is not running on the Z-Wave controller.", flowId, ct),
        };
    }

    private async Task<ConfigFlowResult> GrantAsync(IReadOnlyDictionary<string, object?> answers, string flowId, CancellationToken ct)
    {
        var granted = SecurityClassNames.Keys
            .Where(securityClass => answers.TryGetValue(GrantField(securityClass), out var value) && IsTrue(value))
            .ToList();
        var reply = await _plugin.SendInclusionControlAndAwaitAsync(
            new InclusionControl("grant_security_classes", SecurityClasses: granted, ClientSideAuth: false, FlowId: flowId), ZWavePlugin.AdapterReplyTimeout, ct);
        return reply.Success ? new ConfigFlowResult.NextStep(WaitStep()) : await AbandonAsync(reply.Message, flowId, ct);
    }

    private async Task<ConfigFlowResult> EnterPinAsync(IReadOnlyDictionary<string, object?> answers, string flowId, CancellationToken ct)
    {
        var pin = answers.TryGetValue(FieldPin, out var raw) ? raw?.ToString()?.Trim() : null;
        if (pin is null || !PinPattern().IsMatch(pin))
        {
            return new ConfigFlowResult.Retry("Enter the five-digit PIN, the first five digits of the DSK printed on the device.");
        }

        var reply = await _plugin.SendInclusionControlAndAwaitAsync(new InclusionControl("validate_dsk_and_enter_pin", Pin: pin, FlowId: flowId), ZWavePlugin.AdapterReplyTimeout, ct);
        return reply.Success ? new ConfigFlowResult.NextStep(WaitStep()) : await AbandonAsync(reply.Message, flowId, ct);
    }

    private async Task<ConfigFlowResult> AbandonAsync(string message, string flowId, CancellationToken ct)
    {
        try
        {
            await StopInclusionAsync(flowId, ct);
        }
        catch (Exception)
        {
        }
        return new ConfigFlowResult.Error(message);
    }

    private static ConfigFlowResult Included(ZwaveInclusionStatus status)
    {
        var description = status.LowSecurity == true
            ? $"Node {status.NodeId} joined, but with lower security than intended. {status.Message ?? "Secure bootstrapping did not complete."} Remove it from the network with another Z-Wave tool and include it again to retry secure inclusion."
            : $"Node {status.NodeId} joined the network. It appears as a device once its interview finishes.";
        return new ConfigFlowResult.Finish(new Dictionary<string, object?>
        {
            ["Success"] = true,
            ["NodeId"] = status.NodeId,
            ["Description"] = description,
        });
    }

    private static ConfigFlowStep WaitStep() => ConfigFlowStep.Polling(
        StepWait,
        "Waiting for the device",
        PollIntervalMs,
        "Put the device into inclusion mode now. Inclusion stays open until the device joins or you cancel.");

    internal static readonly IReadOnlyDictionary<int, string> SecurityClassNames = new Dictionary<int, string>
    {
        [2] = "S2 Access Control (locks, garage doors)",
        [1] = "S2 Authenticated",
        [0] = "S2 Unauthenticated",
        [7] = "S0 Legacy",
    };

    internal static string GrantField(int securityClass) => "Grant" + securityClass.ToString(CultureInfo.InvariantCulture);

    private static ConfigFlowStep GrantStep(IReadOnlyList<int> requested) => ConfigFlowStep.Form(
        StepGrant,
        "Grant security classes",
        requested
            .Where(SecurityClassNames.ContainsKey)
            .Select(securityClass => new PluginConfigField(
                GrantField(securityClass),
                SecurityClassNames[securityClass],
                PluginConfigFieldType.Boolean,
                Required: false,
                Sensitive: false,
                DefaultValue: "true",
                Description: null))
            .ToList(),
        description: "The device requests these security classes. Clear a class to refuse it; refusing all of them includes the device without security.");

    private static ConfigFlowStep PinStep(string? dsk) => ConfigFlowStep.Form(
        StepPin,
        "Confirm the device key",
        [
            new PluginConfigField(
                FieldPin,
                "PIN (first five digits of the DSK)",
                PluginConfigFieldType.Password,
                Required: true,
                Sensitive: true,
                DefaultValue: null,
                Description: "Usually underlined on the device label or its QR code sticker."),
        ],
        description: $"Check that the device key printed on the device ends with {dsk}. Enter the five digits that come before it.");

    private static bool IsTrue(object? value) => value switch
    {
        bool b => b,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        JsonElement { ValueKind: JsonValueKind.String } element => bool.TryParse(element.GetString(), out var parsed) && parsed,
        string text => bool.TryParse(text, out var parsed) && parsed,
        _ => false,
    };

    [GeneratedRegex("^[0-9]{5}$")]
    private static partial Regex PinPattern();
}
