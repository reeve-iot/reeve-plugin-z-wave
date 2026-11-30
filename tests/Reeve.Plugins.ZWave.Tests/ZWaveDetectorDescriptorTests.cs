using AwesomeAssertions;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.ZWave;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class ZWaveDetectorDescriptorTests
{
    private static ZwaveNodeValueDescriptor Notification(string notificationTypeLabel, string? property = null) =>
        new("Notification", 0x71, Endpoint: null,
            Property: property ?? notificationTypeLabel,
            PropertyKey: notificationTypeLabel,
            Label: notificationTypeLabel,
            Unit: null,
            Writable: false,
            CurrentValue: null);

    [Fact]
    public void SmokeAlarm_RoutesToSmokeCoDetectorDevice_NotSensorDevice()
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice(
            "inst:42", "Smoke Detector", [Notification("smoke alarm")]);

        discovered.Should().BeOfType<DiscoveredSmokeCoDetectorDevice>(
            "a Notification node with 'smoke alarm' type MUST route to DiscoveredSmokeCoDetectorDevice (NOT DiscoveredSensorDevice) — " +
            "a smoke alarm is not a generic sensor");
    }

    [Fact]
    public void SmokeAlarm_CoreSmokeToggle_IsPresent_WithCorrectStateKey()
    {
        var discovered = (DiscoveredSmokeCoDetectorDevice)ZWaveCommandClassMapper.ClassifyDiscoveredDevice(
            "inst:42", "Smoke Detector", [Notification("smoke alarm")]);

        discovered.Smoke.Should().NotBeNull("the core Smoke toggle must be declared on DiscoveredSmokeCoDetectorDevice");
        discovered.Smoke!.StateKey.Should().Be("smoke",
            "the core Smoke toggle StateKey must be 'smoke' — must match MapNotification FeatureKey");
        discovered.Smoke.IsControllable.Should().BeFalse("smoke detected is read-only");
        discovered.CarbonMonoxide.Should().BeNull("a smoke-only node declares no CO slot");
    }

    [Fact]
    public void SmokeAlarm_SensitivityIsNull_NotReachableFromNotificationCC()
    {
        var discovered = (DiscoveredSmokeCoDetectorDevice)ZWaveCommandClassMapper.ClassifyDiscoveredDevice(
            "inst:42", "Smoke Detector", [Notification("smoke alarm")]);

        discovered.Sensitivity.Should().BeNull(
            "Sensitivity is NOT reachable from Notification CC (Configuration CC 0x70 not exposed) — " +
            "always null for Z-Wave");
    }

    [Fact]
    public void SmokeAlarm_EnrichmentSlots_AreDeclared()
    {
        var discovered = (DiscoveredSmokeCoDetectorDevice)ZWaveCommandClassMapper.ClassifyDiscoveredDevice(
            "inst:42", "Smoke Detector", [Notification("smoke alarm")]);

        discovered.EndOfLife.Should().NotBeNull("EndOfLife enrichment slot must be declared");
        discovered.EndOfLife!.StateKey.Should().Be("smoke_end_of_life");
        discovered.EndOfLife.IsControllable.Should().BeFalse("EndOfLife is read-only");

        discovered.FaultDetected.Should().NotBeNull("FaultDetected enrichment slot must be declared");
        discovered.FaultDetected!.StateKey.Should().Be("smoke_fault");
        discovered.FaultDetected.IsControllable.Should().BeFalse("FaultDetected is read-only");

        discovered.Muted.Should().NotBeNull("Muted enrichment slot must be declared");
        discovered.Muted!.StateKey.Should().Be("smoke_muted");
        discovered.Muted.IsControllable.Should().BeFalse("Muted is read-only");

        discovered.AlarmState.Should().NotBeNull("AlarmState enrichment slot must be declared");
        discovered.AlarmState!.StateKey.Should().Be("smoke_alarm_state");
        discovered.AlarmState.IsControllable.Should().BeFalse("AlarmState is read-only");
        discovered.AlarmState.AllowedValues.Should().BeEquivalentTo(
            new[] { AlarmStateTokens.Normal, AlarmStateTokens.Warning, AlarmStateTokens.Critical },
            "AlarmState must advertise the full canonical domain");
    }

    [Fact]
    public void CoAlarm_RoutesToSmokeCoDetectorDevice_NotSensorDevice()
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice(
            "inst:43", "CO Detector", [Notification("Carbon Monoxide Alarm")]);

        discovered.Should().BeOfType<DiscoveredSmokeCoDetectorDevice>(
            "a Notification node with 'Carbon Monoxide Alarm' type MUST route to DiscoveredSmokeCoDetectorDevice");
    }

    [Fact]
    public void CoAlarm_CoreCarbonMonoxideToggle_IsPresent_WithCorrectStateKey()
    {
        var discovered = (DiscoveredSmokeCoDetectorDevice)ZWaveCommandClassMapper.ClassifyDiscoveredDevice(
            "inst:43", "CO Detector", [Notification("Carbon Monoxide Alarm")]);

        discovered.CarbonMonoxide.Should().NotBeNull("the core CarbonMonoxide toggle must be declared");
        discovered.CarbonMonoxide!.StateKey.Should().Be("carbon_monoxide",
            "StateKey must be 'carbon_monoxide' — must match MapNotification FeatureKey");
        discovered.CarbonMonoxide.IsControllable.Should().BeFalse("CO detected is read-only");
        discovered.Smoke.Should().BeNull("a CO-only node declares no smoke slot");
    }

    [Fact]
    public void CoAlarm_SensitivityIsNull()
    {
        var discovered = (DiscoveredSmokeCoDetectorDevice)ZWaveCommandClassMapper.ClassifyDiscoveredDevice(
            "inst:43", "CO Detector", [Notification("Carbon Monoxide Alarm")]);

        discovered.Sensitivity.Should().BeNull(
            "Sensitivity is NOT reachable from Notification CC — always null for Z-Wave CO detector");
    }

    [Fact]
    public void CoAlarm_EnrichmentSlots_AreDeclared()
    {
        var discovered = (DiscoveredSmokeCoDetectorDevice)ZWaveCommandClassMapper.ClassifyDiscoveredDevice(
            "inst:43", "CO Detector", [Notification("Carbon Monoxide Alarm")]);

        discovered.EndOfLife.Should().NotBeNull("EndOfLife enrichment slot must be declared for CO detector");
        discovered.EndOfLife!.StateKey.Should().Be("co_end_of_life");
        discovered.EndOfLife.IsControllable.Should().BeFalse();

        discovered.FaultDetected.Should().NotBeNull("FaultDetected enrichment slot must be declared for CO detector");
        discovered.FaultDetected!.StateKey.Should().Be("co_fault");
        discovered.FaultDetected.IsControllable.Should().BeFalse();

        discovered.Muted.Should().NotBeNull("Muted enrichment slot must be declared for CO detector");
        discovered.Muted!.StateKey.Should().Be("co_muted");
        discovered.Muted.IsControllable.Should().BeFalse();

        discovered.AlarmState.Should().NotBeNull("AlarmState enrichment slot must be declared for CO detector");
        discovered.AlarmState!.StateKey.Should().Be("co_alarm_state");
        discovered.AlarmState.IsControllable.Should().BeFalse();
        discovered.AlarmState.AllowedValues.Should().BeEquivalentTo(
            new[] { AlarmStateTokens.Normal, AlarmStateTokens.Warning, AlarmStateTokens.Critical });
    }

    [Theory]
    [InlineData("smoke alarm")]
    [InlineData("Smoke Alarm")]
    [InlineData("smoke")]
    public void SmokeLabels_RouteToSmokeCoDetectorDevice(string notificationLabel)
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice(
            "inst:42", "Test Node", [Notification(notificationLabel)]);

        discovered.Should().BeOfType<DiscoveredSmokeCoDetectorDevice>(
            $"notification type '{notificationLabel}' must route to DiscoveredSmokeCoDetectorDevice");
    }

    [Theory]
    [InlineData("Carbon Monoxide Alarm")]
    [InlineData("carbon monoxide")]
    [InlineData("CO alarm")]
    public void CoLabels_RouteToCoDetectorDevice(string notificationLabel)
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice(
            "inst:43", "Test Node", [Notification(notificationLabel)]);

        discovered.Should().BeOfType<DiscoveredSmokeCoDetectorDevice>(
            $"notification type '{notificationLabel}' must route to DiscoveredSmokeCoDetectorDevice");
    }

    [Fact]
    public void CarbonDioxide_MustNOT_RouteToCoDetectorDevice()
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice(
            "inst:44", "CO2 Sensor",
            [new ZwaveNodeValueDescriptor("Sensor Multilevel", 0x31, Endpoint: null,
                Property: "value",
                PropertyKey: "Carbon dioxide (CO₂) level",
                Label: "Carbon dioxide (CO₂) level",
                Unit: "ppm",
                Writable: false,
                CurrentValue: null)]);

        discovered.Should().NotBeOfType<DiscoveredSmokeCoDetectorDevice>(
            "'carbon dioxide' must NOT trigger the CO alarm discriminator (IsCarbonMonoxide guards against this)");
    }

    [Theory]
    [InlineData("water alarm",          "LeakDetected",     "leak")]
    [InlineData("occupancy detected",   "OccupancyDetected","occupancy")]
    [InlineData("motion detection",     "MotionDetected",   "motion")]
    public void NonDetectorNotifications_StillRouteToSensorDevice_NotDetectorDevice(
        string notificationLabel, string slotName, string expectedStateKey)
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice(
            "inst:50", "Security Sensor", [Notification(notificationLabel)]);

        discovered.Should().BeOfType<DiscoveredSensorDevice>(
            $"notification type '{notificationLabel}' must NOT be intercepted by the detector routing arm — " +
            $"it must land in DiscoveredSensorDevice");

        var sensor = (DiscoveredSensorDevice)discovered;

        switch (slotName)
        {
            case "LeakDetected":
                sensor.LeakDetected.Should().NotBeNull("water alarm must fill LeakDetected");
                sensor.LeakDetected!.StateKey.Should().Be(expectedStateKey);
                break;
            case "OccupancyDetected":
                sensor.OccupancyDetected.Should().NotBeNull("occupancy must fill OccupancyDetected");
                sensor.OccupancyDetected!.StateKey.Should().Be(expectedStateKey);
                break;
            case "MotionDetected":
                sensor.MotionDetected.Should().NotBeNull("motion detection must fill MotionDetected");
                sensor.MotionDetected!.StateKey.Should().Be(expectedStateKey);
                break;
        }
    }

    [Fact]
    public void NodeWithBothSmokeAndCONotifications_RoutesToOneDeviceWithBothSlots()
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice(
            "inst:99", "Combo Alarm", [
                Notification("smoke alarm"),
                Notification("Carbon Monoxide Alarm"),
            ]);

        discovered.Should().BeOfType<DiscoveredSmokeCoDetectorDevice>(
            "a node with both smoke+CO Notification CCs must route to DiscoveredSmokeCoDetectorDevice");
        var combo = (DiscoveredSmokeCoDetectorDevice)discovered;

        combo.Smoke.Should().NotBeNull(
            "the Smoke slot must be populated when the node has a smoke alarm Notification CC");
        combo.Smoke!.StateKey.Should().Be("smoke",
            "Smoke StateKey must be 'smoke' — the key MapNotification uses for smoke events");

        combo.CarbonMonoxide.Should().NotBeNull(
            "the CarbonMonoxide slot must be populated when the node has a CO alarm Notification CC");
        combo.CarbonMonoxide!.StateKey.Should().Be("carbon_monoxide",
            "CarbonMonoxide StateKey must be 'carbon_monoxide' — the key MapNotification uses for CO events");
    }

    [Fact]
    public void CombinedNode_EnrichmentKeyPrefixIsSmoke_WhenBothPresent()
    {
        var discovered = (DiscoveredSmokeCoDetectorDevice)ZWaveCommandClassMapper.ClassifyDiscoveredDevice(
            "inst:99", "Combo Alarm", [
                Notification("smoke alarm"),
                Notification("Carbon Monoxide Alarm"),
            ]);

        discovered.EndOfLife.Should().NotBeNull("enrichment slots are always declared");
        discovered.EndOfLife!.StateKey.Should().StartWith("smoke_",
            "when both smoke+CO present, enrichment keys use 'smoke_' prefix (smoke wins — ZWaveCommandClassMapper doc)");
    }

    [Fact]
    public void WaterAlarm_DoesNotRouteToSmokeOrCoDetector()
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice(
            "inst:51", "Water Sensor", [Notification("water alarm")]);

        discovered.Should().NotBeOfType<DiscoveredSmokeCoDetectorDevice>(
            "'water alarm' must NOT route to the unified Smoke/CO detector");
        discovered.Should().BeOfType<DiscoveredSensorDevice>(
            "'water alarm' routes to DiscoveredSensorDevice with LeakDetected");
    }
}
