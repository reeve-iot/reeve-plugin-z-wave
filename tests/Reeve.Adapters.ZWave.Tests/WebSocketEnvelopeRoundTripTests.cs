using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public class WebSocketEnvelopeRoundTripTests
{
    [Fact]
    public void SetApiSchemaEnvelope_HasCorrectStructure()
    {
        var envelope = ZwaveJsCommandEnvelope.Create("msg1", "set_api_schema", extras =>
        {
            extras["schemaVersion"] = JsonValue.Create(35);
        });

        var messageId = envelope.MessageId;
        var command = envelope.Command;
        var type = envelope.Type;
        var hasSchemaVersion = envelope.Extras.ContainsKey("schemaVersion");

        Assert.Equal("msg1", messageId);
        Assert.Equal("set_api_schema", command);
        Assert.Equal("command", type);
        Assert.Single(envelope.Extras);
        Assert.True(hasSchemaVersion);
    }

    [Fact]
    public void StartListeningEnvelope_HasCorrectStructure()
    {
        var envelope = ZwaveJsCommandEnvelope.Create("msg2", "start_listening");

        var messageId = envelope.MessageId;
        var command = envelope.Command;

        Assert.Equal("msg2", messageId);
        Assert.Equal("start_listening", command);
        Assert.Empty(envelope.Extras);
    }

    [Fact]
    public void NodeSetValueEnvelope_HasCorrectStructure()
    {
        var envelope = ZwaveJsCommandEnvelope.Create("msg3", "node.set_value", extras =>
        {
            extras["nodeId"] = JsonValue.Create(2);
            var valueId = new JsonObject
            {
                ["commandClass"] = 0x26,
                ["property"] = "targetValue"
            };
            extras["valueId"] = valueId;
            extras["value"] = JsonValue.Create(75);
        });

        var command = envelope.Command;
        var hasNodeId = envelope.Extras.ContainsKey("nodeId");
        var hasValue = envelope.Extras.ContainsKey("value");

        Assert.Equal("node.set_value", command);
        Assert.True(hasNodeId);
        Assert.True(hasValue);
    }

    [Fact]
    public void BeginInclusionEnvelope_HasCorrectStructure()
    {
        var envelope = ZwaveJsCommandEnvelope.Create("msg4", "controller.begin_inclusion", extras =>
        {
            extras["strategy"] = JsonValue.Create("SecurityS2");
        });

        var command = envelope.Command;
        var hasStrategy = envelope.Extras.ContainsKey("strategy");

        Assert.Equal("controller.begin_inclusion", command);
        Assert.True(hasStrategy);
    }

    [Fact]
    public void ResultEnvelope_DeserializesCorrectly()
    {
        var json = """
        {
            "messageId": "msg5",
            "type": "result",
            "success": true,
            "result": null,
            "errorCode": null,
            "message": null
        }
        """;

        var result = JsonSerializer.Deserialize<ZwaveJsResultEnvelope>(json, ZwaveJsProtocol.JsonOptions);

        Assert.NotNull(result);
        Assert.Equal("msg5", result.MessageId);
        Assert.True(result.Success);
    }

    [Fact]
    public void EventEnvelope_DeserializesCorrectly()
    {
        var json = """
        {
            "type": "event",
            "eventName": "node value updated",
            "event": {
                "nodeId": 2,
                "args": {
                    "commandClass": 38,
                    "commandClassName": "Switch Multilevel",
                    "property": "currentValue",
                    "propertyKey": null,
                    "endpoint": null,
                    "newValue": 75,
                    "prevValue": 50
                }
            }
        }
        """;

        var result = JsonSerializer.Deserialize<ZwaveJsEventEnvelope>(json, ZwaveJsProtocol.JsonOptions);

        Assert.NotNull(result);
        Assert.Equal("node value updated", result.EventName);
    }
}
