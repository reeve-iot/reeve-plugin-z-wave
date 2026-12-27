using System.Text;
using Reeve.Adapters.Protocol;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Adapters.ZWave.SimulatorTests;

[CollectionDefinition(Name)]
public sealed class SimulationCollection : ICollectionFixture<ZWaveSimulation>
{
    public const string Name = "Z-Wave simulation";
}

public sealed class ZWaveSimulation : IAsyncLifetime
{
    private const int LastInterviewedNode = 19;

    private static readonly TimeSpan InterviewDeadline = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan StepDeadline = TimeSpan.FromSeconds(20);

    private TaskCompletionSource _change = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private AdapterProcess? _adapter;

    public SimulatedNetwork Network { get; private set; } = null!;

    public ReeveHost Host { get; private set; } = null!;

    public NetworkKeys Keys { get; } = new();

    public IReadOnlyList<string> AdapterOutput => _adapter!.Output;

    private RecordingDeviceEventSink Sink => Host.Services.DeviceEventSink;

    public async ValueTask InitializeAsync()
    {
        using var deadline = new CancellationTokenSource(InterviewDeadline);
        var workloadInstanceId = Guid.NewGuid();
        Network = await SimulatedNetwork.StartAsync(SignalChange, deadline.Token);
        Host = await ReeveHost.StartAsync(workloadInstanceId, SignalChange, deadline.Token);
        _adapter = AdapterProcess.Start(Network.ControllerAddress, Host.GatewayUrl, workloadInstanceId, Keys);
        await UntilAsync(() => Sink.StateChanges.FirstOrDefault(change => change.DeviceSourceId == SourceId(LastInterviewedNode)),
            "the interview of every node", InterviewDeadline);
    }

    public static string SourceId(int node) => $"default:{node}";

    public Task<TDevice> DiscoveredAsync<TDevice>(int node) where TDevice : TypedDiscoveredDevice =>
        UntilAsync(() => Discovered(node) as TDevice, $"node {node} to be a {typeof(TDevice).Name}");

    public TypedDiscoveredDevice? Discovered(int node) => Sink.Discovered.LastOrDefault(device => device.SourceId == SourceId(node));

    public Task<TState> StateAsync<TState>(int node, Func<TState, bool> expected) where TState : CanonicalDevice =>
        UntilAsync(
            () => Sink.CanonicalStateChanges.LastOrDefault(change => change.DeviceSourceId == SourceId(node))?.State is TState state && expected(state) ? state : null,
            $"the expected {typeof(TState).Name} state of node {node}");

    public Task<string> RawStateAsync(int node, Func<string, bool> expected) =>
        UntilAsync(
            () => Sink.StateChanges.LastOrDefault(change => change.DeviceSourceId == SourceId(node) && expected(change.StateJson))?.StateJson,
            $"the expected raw state of node {node}");

    public Task<DeviceEventOccurredEvent> DeviceEventAsync(int node, Func<DeviceEventOccurredEvent, bool> expected) =>
        UntilAsync(
            () => Sink.DeviceEvents.LastOrDefault(occurred => occurred.DeviceSourceId == SourceId(node) && expected(occurred.Event))?.Event,
            $"the expected event of node {node}");

    public Task<NodeCommand> CommandAsync(int node, Func<NodeCommand, bool> expected) =>
        UntilAsync(() => Network.Commands.LastOrDefault(command => command.Node == node && expected(command)), $"the expected command at node {node}");

    public Task<AdapterCommandResponse> AnswerToLastCommandAsync()
    {
        var command = Host.LastDispatchedCommand;
        return UntilAsync(() => Host.Responses.FirstOrDefault(response => response.CorrelationId == command), $"the answer to command {command}");
    }

    public Task<T> UntilAsync<T>(Func<T?> read, string awaited) where T : class => UntilAsync(read, awaited, StepDeadline);

    private async Task<T> UntilAsync<T>(Func<T?> read, string awaited, TimeSpan within) where T : class
    {
        using var deadline = new CancellationTokenSource(within);
        while (true)
        {
            var change = Volatile.Read(ref _change).Task;
            if (read() is { } value) return value;
            try
            {
                await change.WaitAsync(deadline.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Waited in vain for {awaited}.\n{Transcript()}");
            }
        }
    }

    private void SignalChange() =>
        Interlocked.Exchange(ref _change, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    private string Transcript()
    {
        var text = new StringBuilder();
        foreach (var device in Sink.Discovered.GroupBy(device => device.SourceId)) text.AppendLine($"discovered {device.Last()}");
        foreach (var state in Sink.CanonicalStateChanges.GroupBy(change => change.DeviceSourceId)) text.AppendLine($"state {state.Last().State} raw {state.Last().RawVendorPayload}");
        foreach (var command in Network.Commands) text.AppendLine($"command {command}");
        foreach (var response in Host.Responses) text.AppendLine($"response {response}");
        text.AppendLine("--- simulator ---").AppendJoin('\n', Network.Output.TakeLast(40)).AppendLine();
        text.AppendLine("--- adapter ---").AppendJoin('\n', _adapter?.Output.TakeLast(40) ?? []);
        return text.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        if (Environment.GetEnvironmentVariable("DBG") is { } d) { File.WriteAllLines(d + "/adapter.out", _adapter!.Output); File.WriteAllLines(d + "/sim.out", Network.Output); File.WriteAllLines(d + "/frames.out", Host.Frames.Frames.Select(f => f.Type + " " + f.Envelope.DataKind + " " + f.Envelope.Payload)); }
        if (_adapter is not null) await _adapter.DisposeAsync();
        if (Host is not null) await Host.DisposeAsync();
        if (Network is not null) await Network.DisposeAsync();
    }
}
