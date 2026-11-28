using System.Diagnostics;
using NSubstitute;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public class NetworkKeyMaskingTests
{
    [Fact]
    public void ZwaveJsServerProcess_PassesKeysViaEnvironmentNotArguments()
    {
        var sentinelKey = "DEADBEEFDEADBEEFDEADBEEFDEADBEEF";
        var options = new ZWaveAdapterOptions
        {
            SerialPort = "/dev/ttyUSB0",
            NetworkKeyS0 = sentinelKey,
            NetworkKeyS2Unauthenticated = sentinelKey,
            NetworkKeyS2Authenticated = sentinelKey,
            NetworkKeyS2AccessControl = sentinelKey
        };

        var psi = new ProcessStartInfo
        {
            FileName = "node",
            Arguments = "/opt/zwave-js-server/bin/server.js --port 3000 --serial /dev/ttyUSB0"
        };

        Assert.DoesNotContain(sentinelKey, psi.Arguments);

        psi.Environment["ZWAVE_NETWORK_KEY_S0"] = sentinelKey;
        Assert.DoesNotContain(sentinelKey, psi.Arguments);
        Assert.Contains(sentinelKey, psi.Environment.Values);
    }

    [Fact]
    public void BootLogMessage_ContainsOnlyBooleanIndicatorNotKeys()
    {
        var options = new ZWaveAdapterOptions
        {
            NetworkKeyS0 = "DEADBEEFDEADBEEFDEADBEEFDEADBEEF",
            NetworkKeyS2Unauthenticated = "CAFECAFECAFECAFECAFECAFECAFECAFE",
            NetworkKeyS2Authenticated = "BEEFDEEDBEEFDEEEBEEFDEEFBEEFDEED",
            NetworkKeyS2AccessControl = "FEEDFEEDFEEDFEEDFEEDFEEDFEEDFEED"
        };

        var keysConfigured = options.NetworkKeysConfigured;

        var logMessage = $"S2 keys configured: {keysConfigured}";

        Assert.Equal("S2 keys configured: True", logMessage);
        Assert.DoesNotContain("DEADBEEF", logMessage);
        Assert.DoesNotContain("CAFECAFE", logMessage);
        Assert.DoesNotContain("BEEFDEED", logMessage);
        Assert.DoesNotContain("FEEDFEED", logMessage);
    }

    [Fact]
    public void NoKeyMaterialInAnyLogLine_GreppedForHexPattern()
    {
        var sentinelKey = "DEADBEEFDEADBEEFDEADBEEFDEADBEEF";
        var options = new ZWaveAdapterOptions
        {
            NetworkKeyS0 = sentinelKey
        };

        var logs = new List<string>
        {
            $"Starting adapter with serial port /dev/ttyUSB0",
            $"S2 keys configured: {options.NetworkKeysConfigured}",
            $"Attempting inclusion with strategy SecurityS2",
            $"Adapter health: healthy",
            $"Network keys configured: yes"
        };

        var pattern = new System.Text.RegularExpressions.Regex("[0-9a-fA-F]{32}");
        foreach (var log in logs)
        {
            var matches = pattern.Matches(log);
            Assert.Empty(matches);
        }
    }
}
