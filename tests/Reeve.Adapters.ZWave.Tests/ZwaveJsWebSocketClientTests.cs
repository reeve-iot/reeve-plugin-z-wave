using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public sealed class ZwaveJsWebSocketClientTests
{
    [Fact]
    public async Task Node_added_parses_label_and_writeable_from_value_metadata()
    {
        var client = new ZwaveJsWebSocketClient(NullLogger<ZwaveJsWebSocketClient>.Instance, new ZWaveMetrics());
        NodeAddedEvent? added = null;
        client.NodeAdded += evt => { added = evt; return Task.CompletedTask; };
        const string message = """{"type":"event","event":{"event":"node added","nodeId":14,"node":{"nodeId":14,"values":[{"commandClass":37,"commandClassName":"Switch Binary","endpoint":2,"property":"currentValue","value":false,"metadata":{"label":"Relay 2","writeable":true}}]}}}""";

        await client.DispatchMessageForTestAsync(message);

        var value = Assert.Single(Assert.IsType<NodeInfo>(added!.Node).Values!);
        Assert.Equal("Relay 2", value.Label);
        Assert.True(value.Writeable);
    }

    [Fact]
    public async Task Node_added_drops_secret_values()
    {
        var client = new ZwaveJsWebSocketClient(NullLogger<ZwaveJsWebSocketClient>.Instance, new ZWaveMetrics());
        NodeAddedEvent? added = null;
        client.NodeAdded += evt => { added = evt; return Task.CompletedTask; };
        const string message = """{"type":"event","event":{"event":"node added","nodeId":14,"node":{"nodeId":14,"values":[""" +
            """{"commandClass":99,"commandClassName":"User Code","property":"userCode","propertyKey":1,"value":"1234","metadata":{"secret":true}},""" +
            """{"commandClass":131,"commandClassName":"User Credential","property":"credential","value":"5678"},""" +
            """{"commandClass":200,"commandClassName":"Future","property":"pin","value":"9999","metadata":{"secret":true}},""" +
            """{"commandClass":128,"commandClassName":"Battery","property":"level","value":90,"metadata":{"secret":false}}]}}}""";

        await client.DispatchMessageForTestAsync(message);

        var value = Assert.Single(Assert.IsType<NodeInfo>(added!.Node).Values!);
        Assert.Equal(128, value.CommandClass);
    }

    [Theory]
    [InlineData("interview completed")]
    [InlineData("interview failed")]
    public async Task Dispatches_node_interview_terminal_events(string eventName)
    {
        var client = new ZwaveJsWebSocketClient(NullLogger<ZwaveJsWebSocketClient>.Instance, new ZWaveMetrics());
        var completed = new List<int>();
        var failed = new List<(int NodeId, bool IsFinal)>();
        client.NodeInterviewCompleted += nodeId => { completed.Add(nodeId); return Task.CompletedTask; };
        client.NodeInterviewFailed += (nodeId, isFinal) => { failed.Add((nodeId, isFinal)); return Task.CompletedTask; };

        await client.DispatchMessageForTestAsync($"{{\"type\":\"event\",\"event\":{{\"event\":\"{eventName}\",\"nodeId\":14,\"args\":{{\"isFinal\":true}}}}}}");

        Assert.Equal(eventName == "interview completed" ? new[] { 14 } : Array.Empty<int>(), completed);
        Assert.Equal(eventName == "interview failed" ? new[] { (14, true) } : Array.Empty<(int, bool)>(), failed);
    }

    [Fact]
    public async Task Interview_failure_without_is_final_is_not_final()
    {
        var client = new ZwaveJsWebSocketClient(NullLogger<ZwaveJsWebSocketClient>.Instance, new ZWaveMetrics());
        bool? isFinal = null;
        client.NodeInterviewFailed += (_, final) => { isFinal = final; return Task.CompletedTask; };

        await client.DispatchMessageForTestAsync("""{"type":"event","event":{"event":"interview failed","nodeId":14,"args":{"errorMessage":"x","attempt":1}}}""");

        Assert.False(isFinal);
    }

    [Fact]
    public async Task Node_added_carries_the_endpoint_label_to_its_values()
    {
        var client = new ZwaveJsWebSocketClient(NullLogger<ZwaveJsWebSocketClient>.Instance, new ZWaveMetrics());
        NodeAddedEvent? added = null;
        client.NodeAdded += evt => { added = evt; return Task.CompletedTask; };
        const string message = """{"type":"event","event":{"event":"node added","nodeId":14,"node":{"nodeId":14,"endpoints":[{"nodeId":14,"index":1,"endpointLabel":"Kitchen"},{"nodeId":14,"index":2}],"values":[{"commandClass":37,"commandClassName":"Switch Binary","endpoint":1,"property":"currentValue","value":false,"metadata":{"label":"Current value","writeable":false}},{"commandClass":37,"commandClassName":"Switch Binary","endpoint":2,"property":"currentValue","value":false,"metadata":{"label":"Current value","writeable":false}}]}}}""";

        await client.DispatchMessageForTestAsync(message);

        Assert.Equal(new string?[] { "Kitchen", null }, added!.Node.Values!.Select(v => v.EndpointLabel).ToArray());
    }
}
