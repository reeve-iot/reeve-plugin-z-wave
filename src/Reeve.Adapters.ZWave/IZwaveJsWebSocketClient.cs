namespace Reeve.Adapters.ZWave;

public interface IZwaveJsWebSocketClient : IAsyncDisposable
{
    bool IsConnected { get; }

    event Func<NodeValueUpdatedEvent, Task>? NodeValueUpdated;
    event Func<NodeAddedEvent, Task>? NodeAdded;
    event Func<int, Task>? NodeRemoved;
    event Func<int, Task>? NodeInterviewCompleted;
    event Func<int, bool, Task>? NodeInterviewFailed;
    event Func<int, bool, Task>? NodeReachabilityChanged;
    event Func<NodeValueUnitEvent, Task>? NodeValueUnitReported;
    event Func<string, Task>? Disconnected;
    event Func<ZwaveJsInclusionEvent, Task>? InclusionProgress;

    Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken);
    Task DisconnectAsync(CancellationToken cancellationToken);

    Task<ZwaveJsResultEnvelope> SendCommandAsync(string command, object? args, CancellationToken cancellationToken);

    Task SetApiSchemaAsync(CancellationToken cancellationToken);
    Task StartListeningAsync(CancellationToken cancellationToken);
    Task<ZwaveJsResultEnvelope> NodeSetValueAsync(NodeSetValueArgs args, CancellationToken cancellationToken);
    Task<ZwaveJsResultEnvelope> RefreshInfoAsync(int nodeId, CancellationToken cancellationToken);
    Task<bool> ReadNodeAsync(int nodeId, Action<NodeInfo> applyInMessageOrder, CancellationToken cancellationToken);
    Task<ZwaveJsResultEnvelope> BeginInclusionAsync(BeginInclusionArgs args, CancellationToken cancellationToken);
    Task<ZwaveJsResultEnvelope> StopInclusionAsync(CancellationToken cancellationToken);
}

public sealed class ZwaveJsProtocolException : Exception
{
    public string? ErrorCode { get; }

    public ZwaveJsProtocolException(string message, string? errorCode = null) : base(message)
    {
        ErrorCode = errorCode;
    }
}
