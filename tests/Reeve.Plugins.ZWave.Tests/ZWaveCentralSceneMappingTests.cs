using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Plugins.ZWave;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class ZWaveCentralSceneMappingTests
{
    [Theory]
    [InlineData(0x00, DeviceEventTypeTokens.ButtonSingleClick, 1)]
    [InlineData(0x03, DeviceEventTypeTokens.ButtonDoubleClick, 2)]
    [InlineData(0x04, DeviceEventTypeTokens.ButtonTripleClick, 3)]
    public void MapCentralScene_ClickGesture_ProducesCorrectTokenAndClickCount(
        int keyAttribute, string expectedToken, int expectedClickCount)
    {
        var (eventType, payload) = ZWaveCommandClassMapper.MapZWaveCentralSceneToEvent("1", keyAttribute);

        eventType.Should().Be(expectedToken);
        payload.ClickCount.Should().Be(expectedClickCount, because: "click gestures report their multiplicity as ClickCount");
    }

    [Theory]
    [InlineData(0x02, DeviceEventTypeTokens.ButtonHold)]
    [InlineData(0x01, DeviceEventTypeTokens.ButtonRelease)]
    public void MapCentralScene_HoldAndRelease_ProduceCorrectTokenWithoutClickCount(int keyAttribute, string expectedToken)
    {
        var (eventType, payload) = ZWaveCommandClassMapper.MapZWaveCentralSceneToEvent("1", keyAttribute);

        eventType.Should().Be(expectedToken);
        payload.ClickCount.Should().BeNull(because: "hold/release are not click gestures — no ClickCount");
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("2", 2)]
    [InlineData("8", 8)]
    [InlineData("001", 1)]
    [InlineData("012", 12)]
    public void MapCentralScene_SceneNumber_BecomesButtonIndex(string sceneNumber, int expectedButtonIndex)
    {
        var (_, payload) = ZWaveCommandClassMapper.MapZWaveCentralSceneToEvent(sceneNumber, 0x00);

        payload.ButtonIndex.Should().Be(expectedButtonIndex,
            because: "the Central Scene scene/button number (the value propertyKey) maps to ButtonIndex");
    }

    [Fact]
    public void MapCentralScene_AbsentSceneNumber_LeavesButtonIndexNull()
    {
        var (eventType, payload) = ZWaveCommandClassMapper.MapZWaveCentralSceneToEvent(null, 0x00);

        eventType.Should().Be(DeviceEventTypeTokens.ButtonSingleClick);
        payload.ButtonIndex.Should().BeNull(because: "no scene number → no ButtonIndex (anti-fabrication)");
    }

    [Fact]
    public void MapCentralScene_KeyAttributeAsJsonElementNumber_MapsCorrectly()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("3");
        var (eventType, payload) = ZWaveCommandClassMapper.MapZWaveCentralSceneToEvent("2", doc.RootElement);

        eventType.Should().Be(DeviceEventTypeTokens.ButtonDoubleClick);
        payload.ClickCount.Should().Be(2);
        payload.ButtonIndex.Should().Be(2);
    }

    [Fact]
    public void MapCentralScene_KeyAttributeAsNumericString_MapsCorrectly()
    {
        var (eventType, _) = ZWaveCommandClassMapper.MapZWaveCentralSceneToEvent("1", "2");

        eventType.Should().Be(DeviceEventTypeTokens.ButtonHold);
    }

    [Fact]
    public void MapCentralScene_SceneNumberAsJsonElement_MapsToButtonIndex()
    {
        using var sceneDoc = System.Text.Json.JsonDocument.Parse("\"004\"");
        var (_, payload) = ZWaveCommandClassMapper.MapZWaveCentralSceneToEvent(sceneDoc.RootElement.GetString(), 0x00);

        payload.ButtonIndex.Should().Be(4);
    }

    [Theory]
    [InlineData(0x05)]
    [InlineData(0x06)]
    [InlineData(99)]
    [InlineData(-1)]
    public void MapCentralScene_UnmappedKeyAttribute_FallsToRawWithButtonIndexPreserved(int keyAttribute)
    {
        var (eventType, payload) = ZWaveCommandClassMapper.MapZWaveCentralSceneToEvent("3", keyAttribute);

        eventType.Should().Be(DeviceEventTypeTokens.Raw, because: "key attributes outside the closed set fall to raw, never throw");
        payload.Raw.Should().NotBeNullOrEmpty(because: "the raw escape hatch preserves what the device reported");
        payload.ButtonIndex.Should().Be(3, because: "even on a raw event the known scene number is still surfaced");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-number")]
    public void MapCentralScene_NonNumericKeyAttribute_FallsToRaw(object? keyAttribute)
    {
        var (eventType, payload) = ZWaveCommandClassMapper.MapZWaveCentralSceneToEvent("1", keyAttribute);

        eventType.Should().Be(DeviceEventTypeTokens.Raw);
        payload.Raw.Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x01)]
    [InlineData(0x02)]
    [InlineData(0x03)]
    [InlineData(0x04)]
    [InlineData(0x05)]
    [InlineData(42)]
    public void MapCentralScene_AlwaysProducesKnownEventTypeToken(int keyAttribute)
    {
        var (eventType, _) = ZWaveCommandClassMapper.MapZWaveCentralSceneToEvent("1", keyAttribute);

        DeviceEventTypeTokens.All.Should().Contain(eventType,
            because: "MapZWaveCentralSceneToEvent must always produce a token from the closed DeviceEventTypeTokens.All set");
    }
}
