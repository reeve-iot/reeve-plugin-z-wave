using System.Text.RegularExpressions;
using AwesomeAssertions;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public sealed class ZwaveJsServerStartInfoTests
{
    private const string SentinelKey = "DEADBEEFDEADBEEFDEADBEEFDEADBEEF";

    private static readonly Dictionary<string, string> KeysByServerName = new()
    {
        ["S0_Legacy"] = SentinelKey,
        ["S2_Unauthenticated"] = "0" + SentinelKey[1..],
        ["S2_Authenticated"] = "1" + SentinelKey[1..],
        ["S2_AccessControl"] = "2" + SentinelKey[1..],
    };

    private static readonly string[] OptionsTheBundledServerAccepts =
        ["config", "mock-driver", "port", "host", "disable-dns-sd", "reconnect"];

    private static readonly string[] SecurityKeyNamesTheBundledServerReads =
        ["S0_Legacy", "S2_Unauthenticated", "S2_Authenticated", "S2_AccessControl"];

    private static ZWaveAdapterOptions Options(bool withKeys) => new()
    {
        SerialPort = "/dev/ttyUSB0",
        ZwaveJsServerEntryPoint = "/opt/zwave-js-server/bin/server.js",
        ZwaveJsServerPort = 3000,
        CacheDirectory = "/var/lib/zwave-js",
        NetworkKeyS0 = withKeys ? KeysByServerName["S0_Legacy"] : null,
        NetworkKeyS2Unauthenticated = withKeys ? KeysByServerName["S2_Unauthenticated"] : null,
        NetworkKeyS2Authenticated = withKeys ? KeysByServerName["S2_Authenticated"] : null,
        NetworkKeyS2AccessControl = withKeys ? KeysByServerName["S2_AccessControl"] : null,
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_server_is_started_only_with_options_the_bundled_zwave_js_server_accepts(bool withKeys)
    {
        var psi = ZwaveJsServerProcess.BuildStartInfo(Options(withKeys), "node");

        var options = psi.ArgumentList.Where(a => a.StartsWith("--", StringComparison.Ordinal)).Select(a => a[2..]);
        options.Should().NotBeEmpty().And.OnlyContain(o => OptionsTheBundledServerAccepts.Contains(o),
            "zwave-js-server exits at start on any option it does not know");
        psi.ArgumentList.Skip(1).First().Should().Be("/dev/ttyUSB0");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_server_listens_on_loopback_only_and_advertises_nothing(bool withKeys)
    {
        var psi = ZwaveJsServerProcess.BuildStartInfo(Options(withKeys), "node");
        var args = psi.ArgumentList;

        var hostIndex = args.IndexOf("--host");
        hostIndex.Should().BeGreaterThan(0, "without --host zwave-js-server binds every interface of the pod");
        System.Net.IPAddress.IsLoopback(System.Net.IPAddress.Parse(args[hostIndex + 1])).Should().BeTrue();

        var dnsSdIndex = args.IndexOf("--disable-dns-sd");
        dnsSdIndex.Should().BeGreaterThan(0);
        (dnsSdIndex == args.Count - 1 || args[dnsSdIndex + 1].StartsWith("--", StringComparison.Ordinal)).Should().BeTrue(
            "minimist reads a following plain argument as the flag's value instead of a boolean");
    }

    [Fact]
    public void Configured_keys_reach_the_server_through_its_config_file_and_the_environment_only()
    {
        var options = Options(withKeys: true);

        var psi = ZwaveJsServerProcess.BuildStartInfo(options, "node");

        var configIndex = psi.ArgumentList.IndexOf("--config");
        configIndex.Should().BeGreaterThan(0);
        psi.ArgumentList[configIndex + 1].Should().Be(ZwaveJsServerProcess.SecurityKeysConfigPath(options));
        string.Join(" ", psi.ArgumentList).Should().NotMatchRegex("[0-9a-fA-F]{32}");
        psi.Environment.Values.Should().Contain(SentinelKey);

        var source = ZwaveJsServerProcess.SecurityKeysConfigSource;
        source.Should().NotMatchRegex("[0-9a-fA-F]{32}", "the config file on the volume must never hold a key");
        foreach (var keyName in SecurityKeyNamesTheBundledServerReads)
        {
            var envName = Regex.Match(source, keyName + @": process\.env\.([A-Z0-9_]+)").Groups[1].Value;
            psi.Environment.Should().ContainKey(envName, $"securityKeys.{keyName} is read from the environment");
            psi.Environment[envName].Should().Be(KeysByServerName[keyName]);
        }
    }

    [Fact]
    public void The_gateway_credential_and_the_adapters_own_key_variables_are_not_inherited()
    {
        var environment = new Dictionary<string, string?>
        {
            ["REEVE_WORKLOAD_TOKEN"] = "token",
            ["reeve_workload_token"] = "token",
            ["ZWave__NetworkKeyS0"] = SentinelKey,
            ["ZWAVE__NETWORKKEYS2AUTHENTICATED"] = SentinelKey,
            ["ZWave:NetworkKeyS2AccessControl"] = SentinelKey,
            ["ZWave__SerialPort"] = "/dev/ttyUSB0",
            ["REEVE_GATEWAY_URL"] = "wss://gateway",
            ["PATH"] = "/usr/bin",
        };

        ZwaveJsServerProcess.RemoveInheritedSecrets(environment);

        environment.Keys.Should().BeEquivalentTo("ZWave__SerialPort", "REEVE_GATEWAY_URL", "PATH");
    }

    [Fact]
    public void The_start_info_drops_inherited_key_variables_and_keeps_the_servers_own()
    {
        var inherited = ZwaveJsServerProcess.NetworkKeyVariablePrefix + "StartInfoTest" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(inherited, SentinelKey);
        try
        {
            var psi = ZwaveJsServerProcess.BuildStartInfo(Options(withKeys: true), "node");

            psi.Environment.Should().NotContainKey(inherited);
            psi.Environment.Should().ContainKey("S0_LEGACY_KEY");
        }
        finally
        {
            Environment.SetEnvironmentVariable(inherited, null);
        }
    }

    [Fact]
    public void Without_keys_the_server_runs_without_a_config_file()
    {
        var psi = ZwaveJsServerProcess.BuildStartInfo(Options(withKeys: false), "node");

        psi.ArgumentList.Should().NotContain("--config", "the bundled server refuses a config file without securityKeys.S0_Legacy");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_network_cache_lands_on_the_cache_volume(bool withKeys)
    {
        var options = Options(withKeys);

        var psi = ZwaveJsServerProcess.BuildStartInfo(options, "node");

        psi.WorkingDirectory.Should().Be(options.CacheDirectory,
            "zwave-js keeps its network cache under <working directory>/cache unless told otherwise");
    }
}
