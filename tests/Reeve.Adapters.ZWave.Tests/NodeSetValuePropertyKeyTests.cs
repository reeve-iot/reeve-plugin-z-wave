using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public sealed class NodeSetValuePropertyKeyTests
{
    [Theory]
    [InlineData("1", JsonValueKind.Number)]
    [InlineData("65537", JsonValueKind.Number)]
    [InlineData("001", JsonValueKind.String)]
    [InlineData("Heating", JsonValueKind.String)]
    public void A_numeric_property_key_goes_to_zwave_js_as_a_number(string propertyKey, JsonValueKind expected)
    {
        var args = new NodeSetValueArgs(7, new NodeValueId(0x43, "setpoint", PropertyKey: propertyKey), 21.5);

        var node = JsonSerializer.SerializeToNode(args, typeof(NodeSetValueArgs), ZwaveJsJson.Default)!;

        var key = node["valueId"]!["propertyKey"]!;
        key.GetValueKind().Should().Be(expected);
        key.ToString().Should().Be(propertyKey);
    }

    [Fact]
    public void A_value_without_a_property_key_sends_none()
    {
        var args = new NodeSetValueArgs(7, new NodeValueId(0x26, "targetValue"), 50);

        var node = JsonSerializer.SerializeToNode(args, typeof(NodeSetValueArgs), ZwaveJsJson.Default)!.AsObject();

        node["valueId"]!.AsObject().ContainsKey("propertyKey").Should().BeFalse();
    }
}
