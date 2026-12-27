using System.Collections.Frozen;

namespace Reeve.Adapters.ZWave.Contracts;

public sealed record ZwaveValueUpdateEnvelope(
    string AdapterInstanceId,
    int NodeId,
    string CommandClassName,
    int CommandClass,
    int? Endpoint,
    string Property,
    string? PropertyKey,
    object? Value,
    string? Unit,
    DateTimeOffset Timestamp,
    long SequenceNumber,
    string? PropertyKeyName = null);

public sealed record ZwaveCommandEnvelope(
    string AdapterInstanceId,
    Guid CorrelationId,
    int NodeId,
    string CommandClassName,
    int CommandClass,
    int? Endpoint,
    string Property,
    string? PropertyKey,
    object? Value);

public sealed record ZwaveDiscoveryEnvelope(
    string AdapterInstanceId,
    int NodeId,
    string EventKind,
    string? Manufacturer,
    string? Label,
    string? ProductId,
    string? ProductType,
    string? DeviceClass,
    IReadOnlyList<ZwaveNodeValueDescriptor>? Values,
    DateTimeOffset Timestamp);

public sealed record ZwaveNodeValueDescriptor(
    string CommandClassName,
    int CommandClass,
    int? Endpoint,
    string Property,
    string? PropertyKey,
    string? Label,
    string? Unit,
    bool Writable,
    object? CurrentValue,
    string? PropertyKeyName = null,
    string? EndpointLabel = null);

public sealed record ZwaveControlCommand(
    string AdapterInstanceId,
    Guid CorrelationId,
    string Action,
    int? NodeId,
    string? Strategy,
    IReadOnlyList<int>? SecurityClasses = null,
    bool? ClientSideAuth = null,
    string? Pin = null,
    string? FlowId = null);

public sealed record ZwaveInclusionStatus(
    string Phase,
    IReadOnlyList<int>? RequestedSecurityClasses,
    bool? ClientSideAuth,
    string? Dsk,
    int? NodeId,
    bool? LowSecurity,
    string? Message);

public static class ZwaveInclusionPhases
{
    public const string Idle = "idle";

    public const string WaitingForDevice = "waiting_for_device";

    public const string GrantSecurityClasses = "grant_security_classes";

    public const string ValidateDsk = "validate_dsk";

    public const string Included = "included";

    public const string Failed = "failed";
}

public static class ZWaveDiscoveryMetadataKeys
{
    public const string Values = "values";

    public const string NodeId = "nodeId";

    public const string ProductType = "productType";

    public const string DeviceClass = "deviceClass";
}

public static class ZWaveStateTelemetryKeys
{
    public const string NodeRemoved = "nodeRemoved";

    public const string NodeReachable = "nodeReachable";

    public const string ControllerReady = "controllerReady";

    public const string ControllerError = "controllerError";
}

public static class ZWaveStateExternalIds
{
    public static string ControllerOf(string adapterInstanceId) => $"{adapterInstanceId}:controller";
}

public static class ZwaveCommandKinds
{
    public const string SetValue = "zwave.set_value";

    public const string Control = "zwave.control";
}

public static class ZwaveErrorCodes
{
    public const string S2InclusionDisabled = "s2_inclusion_disabled";
    public const string ZwaveJsServerNotReady = "zwavejs_server_not_ready";
    public const string UnknownNode = "unknown_node";
    public const string ProtocolError = "protocol_error";
    public const string InvalidStrategy = "invalid_strategy";
    public const string InclusionPhaseMismatch = "inclusion_phase_mismatch";
    public const string InclusionAlreadyRunning = "inclusion_already_running";
    public const string SetValueFailed = "set_value_failed";
    public const string CommandTimedOut = "command_timed_out";
}

public enum ZwaveInclusionStrategy
{
    Insecure,
    SecurityS0,
    SecurityS2,
    Default
}

public static class ZWaveForwardedCommandClasses
{
    public static IReadOnlySet<int> Ids { get; } =
        FrozenSet.ToFrozenSet([0x25, 0x26, 0x30, 0x31, 0x32, 0x33, 0x40, 0x43, 0x5B, 0x62, 0x71, 0x80]);
}

public static class ZWaveSecretCommandClasses
{
    public static IReadOnlySet<int> Ids { get; } = FrozenSet.ToFrozenSet([0x63, 0x83]);
}
