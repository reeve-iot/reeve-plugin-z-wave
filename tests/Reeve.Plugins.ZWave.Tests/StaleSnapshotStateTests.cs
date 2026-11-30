using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class StaleSnapshotStateTests
{
    private const string AdapterId = "a";
    private static readonly IReadOnlyList<ZwaveNodeValueDescriptor> StaleSnapshot =
    [
        new("Switch Binary", 0x25, 1, "currentValue", null, null, null, true, false),
        new("Switch Binary", 0x25, 2, "currentValue", null, null, null, true, false)
    ];

    [Fact]
    public async Task Rediscovery_with_a_stale_snapshot_keeps_the_reported_channel_state()
    {
        var (plugin, sink) = Create();
        await Discover(plugin, StaleSnapshot);
        await Update(plugin, 1, true);
        await Discover(plugin, StaleSnapshot);
        await Update(plugin, 2, true);

        LastChannels(sink).Should().Contain((1, true)).And.Contain((2, true));
    }

    [Fact]
    public async Task Redescribe_without_interview_keeps_the_reported_channel_state()
    {
        var (plugin, sink) = Create();
        await Discover(plugin, StaleSnapshot);
        await Update(plugin, 1, true);
        var result = await plugin.RedescribeDeviceAsync("a:2", new RedescribeOptions(Interview: false), CancellationToken.None);
        result.Should().BeOfType<RedescribeResult.Described>();
        await Update(plugin, 2, true);

        LastChannels(sink).Should().Contain((1, true)).And.Contain((2, true));
    }

    [Fact]
    public async Task Rediscovery_seeds_a_channel_that_has_no_reported_value_yet()
    {
        var (plugin, sink) = Create();
        await Discover(plugin, [StaleSnapshot[0], StaleSnapshot[1] with { CurrentValue = null }]);
        await Update(plugin, 1, true);
        await Discover(plugin, [StaleSnapshot[0], StaleSnapshot[1] with { CurrentValue = true }]);
        await Update(plugin, 1, true);

        LastChannels(sink).Should().Contain((1, true)).And.Contain((2, true));
    }

    private static (int, bool)[] LastChannels(IDeviceEventSink sink) =>
        ((SwitchDevice)sink.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync))
            .Select(c => c.GetArguments().OfType<CanonicalDevice>().FirstOrDefault())
            .Last(s => s is not null)!)
        .Channels.Select(c => (c.Index, c.IsOn)).ToArray();

    private static (ZWavePlugin, IDeviceEventSink) Create()
    {
        var sink = Substitute.For<IDeviceEventSink>();
        sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        sink.DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<CanonicalDevice>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        sink.DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(sink);
        host.Logger.Returns(NullLogger.Instance);
        host.TryGet<IWorkloadCommandSender>().Returns((IWorkloadCommandSender?)null);
        var plugin = new ZWavePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["AdapterInstanceId"] = AdapterId }, host);
        return (plugin, sink);
    }

    private static Task Discover(ZWavePlugin plugin, IReadOnlyList<ZwaveNodeValueDescriptor> values)
    {
        var message = new ZwaveDiscoveryEnvelope(AdapterId, 2, "node-added", null, "Double", null, null, null, values, DateTimeOffset.UtcNow);
        var m = typeof(ZWavePlugin).GetMethod("ProcessDiscoveryAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return (Task)m.Invoke(plugin, [message])!;
    }

    private static Task Update(ZWavePlugin plugin, int endpoint, bool value)
    {
        var message = new ZwaveValueUpdateEnvelope(AdapterId, 2, "Switch Binary", 0x25, endpoint, "currentValue", null, value, null, DateTimeOffset.UtcNow, 1);
        var m = typeof(ZWavePlugin).GetMethod("ProcessValueUpdateAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return (Task)m.Invoke(plugin, [JsonSerializer.Serialize(message)])!;
    }
}
