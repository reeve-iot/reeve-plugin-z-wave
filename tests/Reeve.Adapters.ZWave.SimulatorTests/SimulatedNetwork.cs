using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Reeve.Adapters.ZWave.SimulatorTests;

public sealed record NodeCommand(
    int Node, string CommandClass, int Endpoint, JsonElement Value, int? SetpointType = null, int? Scale = null, bool SecurelyReceived = false);

public sealed record JoiningNode(int Node, string Dsk, string Pin);

public sealed partial class SimulatedNetwork : IAsyncDisposable
{
    private const string MessagePrefix = "@simulator ";

    private readonly TaskCompletionSource<int> _port = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<int, TaskCompletionSource> _operations = new();
    private readonly ConcurrentQueue<NodeCommand> _commands = new();
    private readonly ConcurrentDictionary<int, JoiningNode> _joining = new();
    private readonly SemaphoreSlim _input = new(1, 1);
    private readonly Action _changed;
    private ChildProcess _process = null!;
    private int _lastOperation;

    private SimulatedNetwork(Action changed) => _changed = changed;

    public string ControllerAddress { get; private set; } = string.Empty;

    public IReadOnlyList<NodeCommand> Commands => _commands.ToArray();

    public IReadOnlyList<string> Output => _process.Output;

    public bool InclusionOpen { get; private set; }

    public JoiningNode? Joining(int node) => _joining.GetValueOrDefault(node);

    public static async Task<SimulatedNetwork> StartAsync(int[] nodes, Action changed, CancellationToken cancellationToken)
    {
        var network = new SimulatedNetwork(changed);
        network._process = ChildProcess.Start(
            "node",
            [Path.Combine(BuildOutput.ZwaveJsBundle, "node_modules/zwave-js/bin/mock-server.cjs"),
                "--interface", "127.0.0.1", "--port", "0", "--config", BuildOutput.SimulatedNetwork],
            new Dictionary<string, string> { ["SIMULATED_NODES"] = string.Join(',', nodes) },
            network.Receive);
        network.ControllerAddress = $"tcp://127.0.0.1:{await network._port.Task.WaitAsync(cancellationToken)}";
        return network;
    }

    public Task ReportAsync(int node, string report, object options, int endpoint = 0) =>
        RequestAsync(new { operation = "report", node, endpoint, commandClass = report, options });

    public Task SetPoweredAsync(int node, bool powered) => RequestAsync(new { operation = "power", node, powered });

    public ValueTask UnplugControllerAsync() => _process.DisposeAsync();

    public Task PrepareToJoinAsync(int node, string device) => RequestAsync(new { operation = "join", node, device });

    private async Task RequestAsync(object request)
    {
        var id = Interlocked.Increment(ref _lastOperation);
        var completion = _operations[id] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var message = JsonSerializer.SerializeToNode(request)!.AsObject();
        message["id"] = id;

        await _input.WaitAsync();
        try
        {
            await _process.Input.WriteLineAsync(message.ToJsonString());
            await _process.Input.FlushAsync();
        }
        finally
        {
            _input.Release();
        }
        await completion.Task;
    }

    private void Receive(string line)
    {
        if (ListeningLine().Match(line) is { Success: true } listening)
        {
            _port.TrySetResult(int.Parse(listening.Groups[1].ValueSpan));
            return;
        }
        if (!line.StartsWith(MessagePrefix, StringComparison.Ordinal)) return;

        var message = JsonNode.Parse(line[MessagePrefix.Length..])!;
        switch (message["event"]!.GetValue<string>())
        {
            case "command":
                _commands.Enqueue(message.Deserialize<NodeCommand>(JsonSerializerOptions.Web)!);
                break;
            case "inclusion":
                InclusionOpen = message["open"]!.GetValue<bool>();
                break;
            case "joining":
                var joining = message.Deserialize<JoiningNode>(JsonSerializerOptions.Web)!;
                _joining[joining.Node] = joining;
                break;
            case "done":
                _operations[message["id"]!.GetValue<int>()].TrySetResult();
                break;
            case "failed":
                _operations[message["id"]!.GetValue<int>()].TrySetException(
                    new InvalidOperationException(message["message"]!.GetValue<string>()));
                break;
        }
        _changed();
    }

    public ValueTask DisposeAsync() => UnplugControllerAsync();

    [GeneratedRegex(@"^Server listening on tcp://127\.0\.0\.1:(\d+)$")]
    private static partial Regex ListeningLine();
}
