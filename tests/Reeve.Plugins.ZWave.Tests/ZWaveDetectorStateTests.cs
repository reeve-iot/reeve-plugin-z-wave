using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.ZWave;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class ZWaveDetectorStateTests
{
    private static readonly Guid TestId = Guid.NewGuid();

    private static DiscoveredSmokeCoDetectorDevice SmokeDetector() =>
        new("inst:42", "Smoke Detector", null,
            Smoke: new DiscoveredToggleFeature("smoke", "Smoke Detected", IsControllable: false),
            EndOfLife: new DiscoveredToggleFeature("smoke_end_of_life", "End of Life", IsControllable: false),
            FaultDetected: new DiscoveredToggleFeature("smoke_fault", "Fault Detected", IsControllable: false),
            Muted: new DiscoveredToggleFeature("smoke_muted", "Alarm Muted", IsControllable: false),
            Sensitivity: null,
            AlarmState: new DiscoveredEnumFeature("smoke_alarm_state", "Alarm State",
                IsControllable: false, AllowedValues: AlarmStateTokens.All));

    private static DiscoveredSmokeCoDetectorDevice CoDetector() =>
        new("inst:43", "CO Detector", null,
            CarbonMonoxide: new DiscoveredToggleFeature("carbon_monoxide", "CO Detected", IsControllable: false),
            EndOfLife: new DiscoveredToggleFeature("co_end_of_life", "End of Life", IsControllable: false),
            FaultDetected: new DiscoveredToggleFeature("co_fault", "Fault Detected", IsControllable: false),
            Muted: new DiscoveredToggleFeature("co_muted", "Alarm Muted", IsControllable: false),
            Sensitivity: null,
            AlarmState: new DiscoveredEnumFeature("co_alarm_state", "Alarm State",
                IsControllable: false, AllowedValues: AlarmStateTokens.All));

    private static SmokeCoDetectorDevice ParseSmoke(DiscoveredSmokeCoDetectorDevice discovered, string singleKeyPayload)
    {
        var result = ZWaveStateParser.Parse(
            discovered, TestId, discovered.SourceId, discovered.FriendlyName,
            singleKeyPayload, online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SmokeCoDetectorDevice>("Z-Wave smoke node state must parse to a SmokeCoDetectorDevice");
        return (SmokeCoDetectorDevice)result!;
    }

    private static SmokeCoDetectorDevice ParseCo(DiscoveredSmokeCoDetectorDevice discovered, string singleKeyPayload)
    {
        var result = ZWaveStateParser.Parse(
            discovered, TestId, discovered.SourceId, discovered.FriendlyName,
            singleKeyPayload, online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SmokeCoDetectorDevice>("Z-Wave CO node state must parse to a SmokeCoDetectorDevice");
        return (SmokeCoDetectorDevice)result!;
    }

    [Fact]
    public void Smoke_BoolTrue_SmokeDetected_True_EnrichmentNull()
    {
        var result = ParseSmoke(SmokeDetector(), """{"smoke": true}""");

        result.SmokeDetected.Should().BeTrue(
            "'smoke':true (bool) must set SmokeDetected=true");

        result.AlarmState.Should().BeNull("bool form cannot derive AlarmState");
        result.EndOfLife.Should().BeNull("bool form cannot derive EndOfLife");
        result.Muted.Should().BeNull("bool form cannot derive Muted");
        result.FaultDetected.Should().BeNull("bool form cannot derive FaultDetected");
        result.Sensitivity.Should().BeNull("Sensitivity is always null for Z-Wave");
    }

    [Fact]
    public void Smoke_BoolFalse_SmokeDetected_False_EnrichmentNull()
    {
        var result = ParseSmoke(SmokeDetector(), """{"smoke": false}""");

        result.SmokeDetected.Should().BeFalse("'smoke':false must set SmokeDetected=false");

        result.AlarmState.Should().BeNull("bool form cannot derive AlarmState");
        result.EndOfLife.Should().BeNull("bool form: EndOfLife stays null");
        result.Muted.Should().BeNull("bool form: Muted stays null");
        result.FaultDetected.Should().BeNull("bool form: FaultDetected stays null");
    }

    [Fact]
    public void Smoke_Code2_SmokeDetectedTrue_AlarmStateCritical()
    {
        var result = ParseSmoke(SmokeDetector(), """{"smoke": 2}""");

        result.SmokeDetected.Should().BeTrue("event code 2 = detected");
        result.AlarmState.Should().Be(AlarmStateTokens.Critical,
            "event code 2 must produce AlarmState='critical'");

        result.EndOfLife.Should().BeNull("code 2: no EOL event");
        result.Muted.Should().BeNull("code 2: no Muted event");
        result.FaultDetected.Should().BeNull("code 2: no FaultDetected event");
        result.Sensitivity.Should().BeNull("Sensitivity is always null");
    }

    [Fact]
    public void Smoke_Code0_SmokeDetectedFalse_AlarmStateNormal()
    {
        var result = ParseSmoke(SmokeDetector(), """{"smoke": 0}""");

        result.SmokeDetected.Should().BeFalse("event code 0 = idle/clear → SmokeDetected=false");
        result.AlarmState.Should().Be(AlarmStateTokens.Normal,
            "event code 0 must produce AlarmState='normal'");

        result.EndOfLife.Should().BeNull("code 0: clear state, no EOL");
        result.Muted.Should().BeNull("code 0: clear state, no Muted");
        result.FaultDetected.Should().BeNull("code 0: clear state, no FaultDetected");
    }

    [Fact]
    public void Smoke_Code1_SmokeDetectedTrue_AlarmStateCritical()
    {
        var result = ParseSmoke(SmokeDetector(), """{"smoke": 1}""");

        result.SmokeDetected.Should().BeTrue("event code 1 = detected → SmokeDetected=true");
        result.AlarmState.Should().Be(AlarmStateTokens.Critical, "event code 1 → AlarmState='critical'");
    }

    [Fact]
    public void Smoke_Code5_EndOfLifeTrue_AlarmStateWarning_SmokeDetectedFalse()
    {
        var result = ParseSmoke(SmokeDetector(), """{"smoke": 5}""");

        result.EndOfLife.Should().BeTrue("event code 5 = replacement required (EOL) → EndOfLife=true");
        result.AlarmState.Should().Be(AlarmStateTokens.Warning,
            "event code 5 must produce AlarmState='warning'");
        result.SmokeDetected.Should().BeFalse("EOL event: no active smoke detection");
        result.Muted.Should().BeNull("EOL event: Muted stays null");
        result.FaultDetected.Should().BeNull("EOL event: FaultDetected stays null");
        result.Sensitivity.Should().BeNull("Sensitivity always null");
    }

    [Fact]
    public void Smoke_Code4_EndOfLifeTrue_AlarmStateWarning()
    {
        var result = ParseSmoke(SmokeDetector(), """{"smoke": 4}""");

        result.EndOfLife.Should().BeTrue("event code 4 = replacement required → EndOfLife=true");
        result.AlarmState.Should().Be(AlarmStateTokens.Warning, "event code 4 → AlarmState='warning'");
        result.SmokeDetected.Should().BeFalse("replacement event: no active smoke detection");
    }

    [Fact]
    public void Smoke_Code6_MutedTrue_AlarmStateNormal_SmokeDetectedFalse()
    {
        var result = ParseSmoke(SmokeDetector(), """{"smoke": 6}""");

        result.Muted.Should().BeTrue("event code 6 = alarm silenced → Muted=true");
        result.AlarmState.Should().Be(AlarmStateTokens.Normal,
            "event code 6 (alarm silenced) → AlarmState='normal'");
        result.SmokeDetected.Should().BeFalse("alarm silenced: no active smoke detection");
        result.EndOfLife.Should().BeNull("silenced event: EndOfLife stays null");
        result.FaultDetected.Should().BeNull("silenced event: FaultDetected stays null");
    }

    [Fact]
    public void Smoke_Code7_FaultDetectedTrue_AlarmStateWarning()
    {
        var result = ParseSmoke(SmokeDetector(), """{"smoke": 7}""");

        result.FaultDetected.Should().BeTrue("event code 7 = maintenance required → FaultDetected=true");
        result.AlarmState.Should().Be(AlarmStateTokens.Warning, "event code 7 → AlarmState='warning'");
        result.SmokeDetected.Should().BeFalse("maintenance event: no active smoke detection");
        result.EndOfLife.Should().BeNull("maintenance event: EndOfLife stays null");
        result.Muted.Should().BeNull("maintenance event: Muted stays null");
    }

    [Fact]
    public void Smoke_Code8_FaultDetectedTrue_AlarmStateWarning()
    {
        var result = ParseSmoke(SmokeDetector(), """{"smoke": 8}""");

        result.FaultDetected.Should().BeTrue("event code 8 = maintenance required (location test) → FaultDetected=true");
        result.AlarmState.Should().Be(AlarmStateTokens.Warning, "event code 8 → AlarmState='warning'");
    }

    [Fact]
    public void Smoke_Code3_AlarmStateWarning_SmokeDetectedFalse_EnrichmentNull()
    {
        var result = ParseSmoke(SmokeDetector(), """{"smoke": 3}""");

        result.SmokeDetected.Should().BeFalse("test event: not a real smoke detection");
        result.AlarmState.Should().Be(AlarmStateTokens.Warning, "event code 3 (test) → AlarmState='warning'");
        result.EndOfLife.Should().BeNull("test event: EndOfLife stays null");
        result.Muted.Should().BeNull("test event: Muted stays null");
        result.FaultDetected.Should().BeNull("test event: FaultDetected stays null");
    }

    [Theory]
    [InlineData("""{"smoke": true}""")]
    [InlineData("""{"smoke": false}""")]
    [InlineData("""{"smoke": 0}""")]
    [InlineData("""{"smoke": 1}""")]
    [InlineData("""{"smoke": 5}""")]
    [InlineData("""{"smoke": 6}""")]
    [InlineData("""{"smoke": 7}""")]
    public void Smoke_SensitivityIsAlwaysNull_InEveryPayloadForm(string payload)
    {
        var result = ParseSmoke(SmokeDetector(), payload);

        result.Sensitivity.Should().BeNull(
            $"Sensitivity must be null regardless of payload (Configuration CC 0x70 not exposed) — payload: {payload}");
    }

    [Fact]
    public void Co_BoolTrue_CoDetected_True_EnrichmentNull()
    {
        var result = ParseCo(CoDetector(), """{"carbon_monoxide": true}""");

        result.CoDetected.Should().BeTrue(
            "'carbon_monoxide':true (bool) must set CoDetected=true");

        result.AlarmState.Should().BeNull("bool form cannot derive AlarmState for CO");
        result.EndOfLife.Should().BeNull("bool form: EndOfLife null for CO");
        result.Muted.Should().BeNull("bool form: Muted null for CO");
        result.FaultDetected.Should().BeNull("bool form: FaultDetected null for CO");
        result.Sensitivity.Should().BeNull("Sensitivity always null");
        result.CoPpm.Should().BeNull("CoPpm requires Multilevel Sensor CC, not Notification CC — always null");
    }

    [Fact]
    public void Co_BoolFalse_CoDetected_False_EnrichmentNull()
    {
        var result = ParseCo(CoDetector(), """{"carbon_monoxide": false}""");

        result.CoDetected.Should().BeFalse("'carbon_monoxide':false must set CoDetected=false");
        result.AlarmState.Should().BeNull("bool form: AlarmState null");
    }

    [Fact]
    public void Co_Code1_CoDetectedTrue_AlarmStateCritical()
    {
        var result = ParseCo(CoDetector(), """{"carbon_monoxide": 1}""");

        result.CoDetected.Should().BeTrue("event code 1 = CO detected → CoDetected=true");
        result.AlarmState.Should().Be(AlarmStateTokens.Critical, "event code 1 → AlarmState='critical'");
        result.Sensitivity.Should().BeNull("Sensitivity always null");
    }

    [Fact]
    public void Co_Code0_CoDetectedFalse_AlarmStateNormal()
    {
        var result = ParseCo(CoDetector(), """{"carbon_monoxide": 0}""");

        result.CoDetected.Should().BeFalse("event code 0 = idle → CoDetected=false");
        result.AlarmState.Should().Be(AlarmStateTokens.Normal, "event code 0 → AlarmState='normal'");
    }

    [Fact]
    public void Co_Code5_EndOfLifeTrue_AlarmStateWarning()
    {
        var result = ParseCo(CoDetector(), """{"carbon_monoxide": 5}""");

        result.EndOfLife.Should().BeTrue("event code 5 = EOL → EndOfLife=true for CO detector");
        result.AlarmState.Should().Be(AlarmStateTokens.Warning, "EOL event → AlarmState='warning'");
        result.CoDetected.Should().BeFalse("EOL: no active CO detection");
    }

    [Fact]
    public void Co_Code6_MutedTrue_AlarmStateNormal()
    {
        var result = ParseCo(CoDetector(), """{"carbon_monoxide": 6}""");

        result.Muted.Should().BeTrue("event code 6 = alarm silenced → Muted=true for CO detector");
        result.AlarmState.Should().Be(AlarmStateTokens.Normal, "alarm silenced → AlarmState='normal'");
        result.CoDetected.Should().BeFalse("alarm silenced: no active CO detection");
    }

    [Fact]
    public void Co_Code7_FaultDetectedTrue_AlarmStateWarning()
    {
        var result = ParseCo(CoDetector(), """{"carbon_monoxide": 7}""");

        result.FaultDetected.Should().BeTrue("event code 7 = maintenance → FaultDetected=true for CO detector");
        result.AlarmState.Should().Be(AlarmStateTokens.Warning, "maintenance event → AlarmState='warning'");
    }

    [Theory]
    [InlineData(0, false, "normal",   false, false, false)]
    [InlineData(1, true,  "critical", false, false, false)]
    [InlineData(2, true,  "critical", false, false, false)]
    [InlineData(3, false, "warning",  false, false, false)]
    [InlineData(4, false, "warning",  true,  false, false)]
    [InlineData(5, false, "warning",  true,  false, false)]
    [InlineData(6, false, "normal",   false, true,  false)]
    [InlineData(7, false, "warning",  false, false, true)]
    [InlineData(8, false, "warning",  false, false, true)]
    public void InterpretAlarmEventCode_EveryStandardCode_ProducesCorrectFields(
        int code, bool expectedDetected, string expectedAlarmState,
        bool expectedEolNotNull, bool expectedMutedNotNull, bool expectedFaultNotNull)
    {
        var result = ZWaveStateParser.InterpretAlarmEventCode(code);

        result.Should().NotBeNull($"code {code} is a standard Z-Wave Notification code → must return a value");
        result!.Value.Detected.Should().Be(expectedDetected,
            $"code {code}: Detected={expectedDetected}");
        result.Value.AlarmState.Should().Be(expectedAlarmState,
            $"code {code}: AlarmState='{expectedAlarmState}'");

        if (expectedEolNotNull)
            result.Value.EndOfLife.Should().BeTrue($"code {code}: EndOfLife must be true");
        else
            result.Value.EndOfLife.Should().BeNull($"code {code}: EndOfLife must be null");

        if (expectedMutedNotNull)
            result.Value.Muted.Should().BeTrue($"code {code}: Muted must be true");
        else
            result.Value.Muted.Should().BeNull($"code {code}: Muted must be null");

        if (expectedFaultNotNull)
            result.Value.FaultDetected.Should().BeTrue($"code {code}: FaultDetected must be true");
        else
            result.Value.FaultDetected.Should().BeNull($"code {code}: FaultDetected must be null");
    }

    [Fact]
    public void InterpretAlarmEventCode_NullCode_ReturnsNull()
    {
        var result = ZWaveStateParser.InterpretAlarmEventCode(null);

        result.Should().BeNull("null code → null result (triggers bool/string fallback path in caller)");
    }

    [Fact]
    public void InterpretAlarmEventCode_UnknownVendorCode_BoolStyleDetected_NoEnrichment()
    {
        var result = ZWaveStateParser.InterpretAlarmEventCode(99);

        result.Should().NotBeNull("an unknown code still returns a result (bool-style)");
        result!.Value.Detected.Should().BeTrue("code 99 ≠ 0 → Detected=true (unknown vendor code)");
        result.Value.AlarmState.Should().BeNull("unknown code: AlarmState null (no enrichment)");
        result.Value.EndOfLife.Should().BeNull("unknown code: EndOfLife null");
        result.Value.Muted.Should().BeNull("unknown code: Muted null");
        result.Value.FaultDetected.Should().BeNull("unknown code: FaultDetected null");
    }

    [Fact]
    public void InterpretAlarmEventCode_UnknownCodeZero_Detected_IsFalse()
    {
        var result = ZWaveStateParser.InterpretAlarmEventCode(0);

        result.Should().NotBeNull();
        result!.Value.Detected.Should().BeFalse("code 0 → Detected=false (idle/clear)");
    }

    private static DiscoveredGasDetectorDevice GasDetector() =>
        new("inst:44", "Gas Detector", null,
            GasDetected: new DiscoveredToggleFeature("gas", "Gas Detected", IsControllable: false),
            EndOfLife: new DiscoveredToggleFeature("gas_end_of_life", "End of Life", IsControllable: false),
            FaultDetected: new DiscoveredToggleFeature("gas_fault", "Fault Detected", IsControllable: false),
            Muted: new DiscoveredToggleFeature("gas_muted", "Alarm Muted", IsControllable: false),
            Sensitivity: null,
            AlarmState: new DiscoveredEnumFeature("gas_alarm_state", "Alarm State",
                IsControllable: false, AllowedValues: AlarmStateTokens.All));

    private static GasDetectorDevice ParseGas(DiscoveredGasDetectorDevice discovered, string singleKeyPayload)
    {
        var result = ZWaveStateParser.Parse(
            discovered, TestId, discovered.SourceId, discovered.FriendlyName,
            singleKeyPayload, online: true, lastUpdateUtc: null);

        result.Should().BeOfType<GasDetectorDevice>("Z-Wave gas node state must parse to a GasDetectorDevice");
        return (GasDetectorDevice)result!;
    }

    [Fact]
    public void Gas_BoolTrue_GasDetectedTrue_EnrichmentNull()
    {
        var result = ParseGas(GasDetector(), """{"gas": true}""");

        result.GasDetected.Should().BeTrue("'gas':true (bool) must set GasDetected=true");
        result.AlarmState.Should().BeNull("bool form cannot derive AlarmState");
        result.EndOfLife.Should().BeNull("bool form cannot derive EndOfLife");
        result.Muted.Should().BeNull("bool form cannot derive Muted");
        result.FaultDetected.Should().BeNull("bool form cannot derive FaultDetected");
        result.GasConcentration.Should().BeNull("gas ppm needs a Multilevel Sensor CC node, not Notification CC");
        result.Sensitivity.Should().BeNull("Sensitivity is always null for Z-Wave Notification CC");
    }

    [Fact]
    public void Gas_Code1_GasDetectedTrue_AlarmStateCritical()
    {
        var result = ParseGas(GasDetector(), """{"gas": 1}""");

        result.GasDetected.Should().BeTrue("event code 1 = detected → GasDetected=true");
        result.AlarmState.Should().Be(AlarmStateTokens.Critical, "event code 1 → AlarmState='critical'");
    }

    [Fact]
    public void Gas_Code0_GasDetectedFalse_AlarmStateNormal()
    {
        var result = ParseGas(GasDetector(), """{"gas": 0}""");

        result.GasDetected.Should().BeFalse("event code 0 = idle/clear → GasDetected=false");
        result.AlarmState.Should().Be(AlarmStateTokens.Normal, "event code 0 → AlarmState='normal'");
    }

    [Fact]
    public void Gas_Code5_EndOfLifeTrue_AlarmStateWarning()
    {
        var result = ParseGas(GasDetector(), """{"gas": 5}""");

        result.EndOfLife.Should().BeTrue("event code 5 = replacement required (EOL) → EndOfLife=true");
        result.AlarmState.Should().Be(AlarmStateTokens.Warning, "event code 5 → AlarmState='warning'");
        result.GasDetected.Should().BeFalse("EOL event: no active gas detection");
    }
}
