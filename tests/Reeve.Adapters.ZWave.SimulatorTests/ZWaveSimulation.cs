using System.Text;
using Reeve.Adapters.Protocol;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Adapters.ZWave.TestSupport;
using Xunit;

namespace Reeve.Adapters.ZWave.SimulatorTests;

[CollectionDefinition(Name)]
public sealed class SimulationCollection : ICollectionFixture<ZWaveSimulation>
{
    public const string Name = "Z-Wave simulation";
}

public sealed class ZWaveSimulation : IAsyncLifetime
{
    private const int LastInterviewedNode = 26;

    private static readonly TimeSpan InterviewDeadline = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan StepDeadline = TimeSpan.FromSeconds(20);

    private readonly ChangeSignal _changed = new();
    private readonly int[] _nodes;
    private AdapterProcess? _adapter;

    public ZWaveSimulation() : this([], new NetworkKeys())
    {
    }

    private ZWaveSimulation(int[] nodes, NetworkKeys keys)
    {
        _nodes = nodes;
        Keys = keys;
    }

    public static async Task<ZWaveSimulation> StartAsync(int[] nodes, NetworkKeys? keys = null)
    {
        var simulation = new ZWaveSimulation(nodes, keys ?? new NetworkKeys());
        try
        {
            await simulation.StartAsync();
            return simulation;
        }
        catch
        {
            await simulation.DisposeAsync();
            throw;
        }
    }

    public SimulatedNetwork Network { get; private set; } = null!;

    public ReeveHost Host { get; private set; } = null!;

    public NetworkKeys Keys { get; }

    public IReadOnlyList<string> AdapterOutput => _adapter!.Output;

    private RecordingDeviceEventSink Sink => Host.Services.DeviceEventSink;

    public async ValueTask InitializeAsync()
    {
        await StartAsync();
        await UntilAsync(() => Sink.CanonicalStateChanges.FirstOrDefault(change => change.DeviceSourceId == SourceId(LastInterviewedNode)),
            "the interview of every node", InterviewDeadline);
    }

    private async Task StartAsync()
    {
        using var deadline = new CancellationTokenSource(InterviewDeadline);
        var workloadInstanceId = Guid.NewGuid();
        Network = await SimulatedNetwork.StartAsync(_nodes, _changed.Raise, deadline.Token);
        Host = await ReeveHost.StartAsync(workloadInstanceId, _changed.Raise, deadline.Token);
        _adapter = AdapterProcess.Start(Network.ControllerAddress, Host.GatewayUrl, workloadInstanceId, Keys, _changed.Raise);
    }

    public Task StopAdapterAsync() => _adapter!.StopAsync();

    public IReadOnlyList<TypedDiscoveredDevice> Announcements(int node) =>
        [.. Sink.Discovered.Where(device => device.SourceId == SourceId(node))];

    public double? LastBatteryLevel(int node) =>
        (Sink.CanonicalStateChanges.LastOrDefault(change => change.DeviceSourceId == SourceId(node))?.State as SensorDevice)?.BatteryLevel;

    public Task RestartAdapterAsync() => _adapter!.RestartAsync();

    public IReadOnlyDictionary<string, TypedDiscoveredDevice> LastDiscovered() =>
        Sink.Discovered.GroupBy(device => device.SourceId).ToDictionary(discoveries => discoveries.Key, discoveries => discoveries.Last());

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

    public Task AvailabilityAsync(int node, bool online) =>
        UntilAsync(() => Sink.AvailabilityChanges.LastOrDefault(change => change.DeviceSourceId == SourceId(node)) is { } change && change.Online == online ? change : null,
            $"node {node} to be {(online ? "online" : "offline")}");

    public Task<PluginHealthReport> HealthAsync(PluginHealthStatus status) =>
        UntilAsync(() => Host.Plugin.GetHealth() is { } health && health.Status == status ? health : null, $"the plugin to be {status}");

    public Task ControllerInclusionAsync(bool open, TimeSpan? within = null) =>
        UntilAsync(() => Network.InclusionOpen == open ? Network : null, $"the controller to {(open ? "open" : "end")} inclusion", within ?? StepDeadline);

    public Task<T> UntilAsync<T>(Func<T?> read, string awaited) where T : class => UntilAsync(read, awaited, StepDeadline);

    private Task<T> UntilAsync<T>(Func<T?> read, string awaited, TimeSpan within) where T : class =>
        _changed.UntilAsync(read, () => $"{awaited}.\n{Transcript()}", within);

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
        if (_adapter is not null) await _adapter.DisposeAsync();
        if (Host is not null) await Host.DisposeAsync();
        if (Network is not null) await Network.DisposeAsync();
    }
}
