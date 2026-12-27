namespace Reeve.Adapters.ZWave.Tests;

internal sealed class FakeZwaveJsWebSocketClient : IZwaveJsWebSocketClient
{
    public bool IsConnected { get; set; } = true;

    public event Func<NodeValueUpdatedEvent, Task>? NodeValueUpdated;
    public event Func<NodeAddedEvent, Task>? NodeAdded;
    public event Func<int, Task>? NodeRemoved;
    public event Func<int, Task>? NodeInterviewCompleted;
    public event Func<int, bool, Task>? NodeInterviewFailed;
#pragma warning disable CS0067
    public event Func<string, Task>? Disconnected;
#pragma warning restore CS0067
    public event Func<ZwaveJsInclusionEvent, Task>? InclusionProgress;
    public event Func<int, bool, Task>? NodeReachabilityChanged;
    public event Func<NodeValueUnitEvent, Task>? NodeValueUnitReported;

    public Action? Changed { get; set; }

    public ZwaveJsResultEnvelope NextResult { get; set; } = new("m", true, null, null, null);
    public NodeSetValueArgs? LastSetValue { get; private set; }
    public string? LastControlAction { get; private set; }
    public BeginInclusionArgs? LastBeginInclusion { get; private set; }
    public Func<BeginInclusionArgs, Task<ZwaveJsResultEnvelope>>? BeginInclusionResponder { get; set; }
    public Func<string, Task<ZwaveJsResultEnvelope>>? SendCommandResponder { get; set; }
    public List<string> ControlActions { get; } = [];
    public Func<Task<ZwaveJsResultEnvelope>>? StopInclusionResponder { get; set; }
    public List<(string Command, object? Args)> SentCommands { get; } = [];
    public Func<NodeSetValueArgs, ZwaveJsResultEnvelope>? SetValueResponder { get; set; }
    public Func<CancellationToken, Task<ZwaveJsResultEnvelope>>? SetValueCompletion { get; set; }
    public Func<int, CancellationToken, Task<ZwaveJsResultEnvelope>>? RefreshResponder { get; set; }
    public Func<int, CancellationToken, Task<NodeInfo?>>? CurrentNodeInfoResponder { get; set; }
    public Func<Task>? AfterNodeRead { get; set; }
    private readonly Dictionary<int, NodeInfo> _currentNodes = new();

    public Task RaiseValueUpdatedAsync(NodeValueUpdatedEvent evt) => NodeValueUpdated?.Invoke(evt) ?? Task.CompletedTask;
    public Task RaiseNodeAddedAsync(NodeAddedEvent evt)
    {
        _currentNodes[evt.NodeId] = evt.Node;
        return NodeAdded?.Invoke(evt) ?? Task.CompletedTask;
    }
    public Task RaiseNodeRemovedAsync(int nodeId) => NodeRemoved?.Invoke(nodeId) ?? Task.CompletedTask;
    public Task RaiseInterviewCompletedAsync(int nodeId) => NodeInterviewCompleted?.Invoke(nodeId) ?? Task.CompletedTask;
    public Task RaiseInterviewFailedAsync(int nodeId, bool isFinal = false) => NodeInterviewFailed?.Invoke(nodeId, isFinal) ?? Task.CompletedTask;
    public Task RaiseDisconnectedAsync(string reason) => Disconnected?.Invoke(reason) ?? Task.CompletedTask;
    public Task RaiseNodeReachabilityChangedAsync(int nodeId, bool reachable) => NodeReachabilityChanged?.Invoke(nodeId, reachable) ?? Task.CompletedTask;
    public Task RaiseNodeValueUnitReportedAsync(NodeValueUnitEvent evt) => NodeValueUnitReported?.Invoke(evt) ?? Task.CompletedTask;
    public Task RaiseInclusionProgressAsync(ZwaveJsInclusionEvent evt) => InclusionProgress?.Invoke(evt) ?? Task.CompletedTask;

    public int ConnectCalls { get; private set; }
    public int DisconnectCalls { get; private set; }

    public Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken)
    {
        ConnectCalls++;
        IsConnected = true;
        Changed?.Invoke();
        return Task.CompletedTask;
    }
    public bool RaiseDisconnectedOnDisconnect { get; set; }
    public Action? OnDisconnect { get; set; }

    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        DisconnectCalls++;
        OnDisconnect?.Invoke();
        IsConnected = false;
        if (RaiseDisconnectedOnDisconnect)
        {
            await RaiseDisconnectedAsync("remote_closed");
        }
    }

    public Task<ZwaveJsResultEnvelope> SendCommandAsync(string command, object? args, CancellationToken cancellationToken)
    {
        SentCommands.Add((command, args));
        return SendCommandResponder?.Invoke(command) ?? Task.FromResult(NextResult);
    }

    public Task SetApiSchemaAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Func<Task>? OnStartListening { get; set; }
    public Task StartListeningAsync(CancellationToken cancellationToken) => OnStartListening?.Invoke() ?? Task.CompletedTask;

    public Task<ZwaveJsResultEnvelope> NodeSetValueAsync(NodeSetValueArgs args, CancellationToken cancellationToken)
    {
        LastSetValue = args;
        Changed?.Invoke();
        if (SetValueCompletion is not null) return SetValueCompletion(cancellationToken);
        return Task.FromResult(SetValueResponder?.Invoke(args) ?? NextResult);
    }

    public Task<ZwaveJsResultEnvelope> RefreshInfoAsync(int nodeId, CancellationToken cancellationToken) =>
        RefreshResponder?.Invoke(nodeId, cancellationToken) ?? Task.FromResult(NextResult);

    public async Task<bool> ReadNodeAsync(int nodeId, Action<NodeInfo> applyInMessageOrder, CancellationToken cancellationToken)
    {
        var node = CurrentNodeInfoResponder is null
            ? _currentNodes.GetValueOrDefault(nodeId)
            : await CurrentNodeInfoResponder(nodeId, cancellationToken);
        if (node is null) return false;
        applyInMessageOrder(node);
        if (AfterNodeRead is not null) await AfterNodeRead();
        return true;
    }

    public Task<ZwaveJsResultEnvelope> BeginInclusionAsync(BeginInclusionArgs args, CancellationToken cancellationToken)
    {
        LastControlAction = "begin_inclusion";
        ControlActions.Add("begin_inclusion");
        LastBeginInclusion = args;
        return BeginInclusionResponder?.Invoke(args) ?? Task.FromResult(NextResult);
    }

    public Task<ZwaveJsResultEnvelope> StopInclusionAsync(CancellationToken cancellationToken)
    {
        LastControlAction = "stop_inclusion";
        ControlActions.Add("stop_inclusion");
        Changed?.Invoke();
        return StopInclusionResponder?.Invoke() ?? Task.FromResult(NextResult);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FakeHealthSource : IZwaveJsHealthSource
{
    public bool IsHealthy { get; set; }
    public bool IsCrashLooping { get; set; }
    public string? LastError { get; set; }
    public long RestartCount { get; set; }
    public event Action? Changed;
    public void RaiseChanged() => Changed?.Invoke();
}
