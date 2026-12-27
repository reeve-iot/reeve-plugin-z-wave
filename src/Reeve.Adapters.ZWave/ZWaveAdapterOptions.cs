namespace Reeve.Adapters.ZWave;

public sealed class ZWaveAdapterOptions
{
    public string AdapterInstanceId { get; set; } = "default";

    public string SerialPort { get; set; } = "/dev/ttyUSB0";

    public string ZwaveJsServerEntryPoint { get; set; } = "/opt/zwave-js-server/bin/server.js";

    public int ZwaveJsServerPort { get; set; } = 3000;

    public string CacheDirectory { get; set; } = "/var/lib/zwave-js";

    public string KeyHashStateFile { get; set; } = "/var/lib/zwave-js/.key-hash";

    public string? NetworkKeyS0 { get; set; }

    public string? NetworkKeyS2Unauthenticated { get; set; }

    public string? NetworkKeyS2Authenticated { get; set; }

    public string? NetworkKeyS2AccessControl { get; set; }

    public bool NetworkKeysConfigured =>
        NamedNetworkKeys.All(key => !string.IsNullOrEmpty(key.Value)) && NetworkKeyError is null;

    public string? NetworkKeyError
    {
        get
        {
            if (NamedNetworkKeys.All(key => string.IsNullOrEmpty(key.Value))) return null;

            foreach (var (name, value) in NamedNetworkKeys)
            {
                if (string.IsNullOrEmpty(value))
                {
                    return $"The {name} is missing. Enter all four network keys, or none.";
                }
                if (!IsValidHexKey(value))
                {
                    return $"The {name} is not 32 hexadecimal characters.";
                }
            }

            var repeated = NamedNetworkKeys.GroupBy(key => key.Value!, StringComparer.OrdinalIgnoreCase).FirstOrDefault(keys => keys.Count() > 1);
            return repeated is null
                ? null
                : $"The {string.Join(" and the ", repeated.Select(key => key.Name))} are the same. Every network key must be different.";
        }
    }

    private (string Name, string? Value)[] NamedNetworkKeys =>
    [
        ("S0 network key", NetworkKeyS0),
        ("S2 Unauthenticated key", NetworkKeyS2Unauthenticated),
        ("S2 Authenticated key", NetworkKeyS2Authenticated),
        ("S2 Access Control key", NetworkKeyS2AccessControl),
    ];

    public string GatewayUrl { get; set; } = string.Empty;

    public string WorkloadToken { get; set; } = string.Empty;

    public string SpecHash { get; set; } = string.Empty;

    public string? InstanceId { get; set; }

    public string AppVersion { get; set; } = "0.0.0-dev";

    public string? ApiSchema { get; set; }

    public TimeSpan StatePublishInterval { get; set; } = TimeSpan.FromSeconds(30);

    public string EffectiveInstanceId =>
        string.IsNullOrWhiteSpace(InstanceId) ? AdapterInstanceId : InstanceId!;

    public SupervisorOptions Supervisor { get; set; } = new();

    public sealed class SupervisorOptions
    {
        public double BackoffInitialSeconds { get; set; } = 1;
        public double BackoffMaxSeconds { get; set; } = 30;
        public int CrashLoopWindowSeconds { get; set; } = 60;
        public int CrashLoopMaxCrashes { get; set; } = 3;
        public double SubprocessReadyTimeoutSeconds { get; set; } = 30;
    }

    private static bool IsValidHexKey(string value) => value.Length == 32 && value.All(char.IsAsciiHexDigit);
}
