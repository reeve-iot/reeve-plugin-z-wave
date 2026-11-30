using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public sealed class ZwaveJsInclusionTrafficTests
{
    private readonly ZwaveJsWebSocketClient _client = new(NullLogger<ZwaveJsWebSocketClient>.Instance, new ZWaveMetrics());
    private readonly List<ZwaveJsInclusionEvent> _events = [];

    public ZwaveJsInclusionTrafficTests() =>
        _client.InclusionProgress += evt => { _events.Add(evt); return Task.CompletedTask; };

    [Fact]
    public async Task A_grant_request_carries_the_requested_security_classes()
    {
        await _client.DispatchMessageForTestAsync(ControllerEvent("grant security classes", new JsonObject
        {
            ["requested"] = new JsonObject { ["securityClasses"] = new JsonArray(2, 1, 0, 7), ["clientSideAuth"] = false },
        }));

        var evt = _events.Should().ContainSingle().Subject;
        evt.Name.Should().Be("grant security classes");
        evt.RequestedSecurityClasses.Should().Equal(2, 1, 0, 7);
        evt.ClientSideAuth.Should().BeFalse();
    }

    [Fact]
    public async Task A_pin_request_carries_the_partial_device_key()
    {
        await _client.DispatchMessageForTestAsync(ControllerEvent("validate dsk and enter pin", new JsonObject
        {
            ["dsk"] = "-11111-22222-33333-44444-55555-66666-77777",
        }));

        _events.Should().ContainSingle().Which.Dsk.Should().Be("-11111-22222-33333-44444-55555-66666-77777");
    }

    [Theory]
    [InlineData("inclusion aborted")]
    [InlineData("inclusion failed")]
    public async Task Inclusion_outcomes_are_raised(string eventName)
    {
        await _client.DispatchMessageForTestAsync(ControllerEvent(eventName, new JsonObject()));

        _events.Should().ContainSingle().Which.Name.Should().Be(eventName);
    }

    [Fact]
    public async Task A_node_added_during_inclusion_reports_whether_it_joined_with_low_security()
    {
        await _client.DispatchMessageForTestAsync(RealZwaveJsServerTrafficTests.Fixture("node-added-event.json"));

        var evt = _events.Should().ContainSingle().Subject;
        evt.Name.Should().Be("node added");
        evt.NodeId.Should().Be(6);
        evt.LowSecurity.Should().BeFalse();
    }

    [Fact]
    public void Inclusion_requests_use_the_field_names_zwave_js_server_reads()
    {
        Serialize(new BeginInclusionArgs(new InclusionOptions(ZwaveJsInclusionStrategies.Default)))
            .Should().Be("""{"options":{"strategy":0}}""");
        Serialize(new GrantSecurityClassesArgs(new InclusionGrant([1, 7], false)))
            .Should().Be("""{"inclusionGrant":{"securityClasses":[1,7],"clientSideAuth":false}}""");
        Serialize(new ValidateDskAndEnterPinArgs("12345"))
            .Should().Be("""{"pin":"12345"}""");
    }

    private static string Serialize(object args) =>
        JsonSerializer.SerializeToNode(args, args.GetType(), ZwaveJsJson.Default)!.ToJsonString();

    private static string ControllerEvent(string name, JsonObject fields)
    {
        fields["source"] = "controller";
        fields["event"] = name;
        return new JsonObject { ["type"] = "event", ["event"] = fields }.ToJsonString();
    }
}
