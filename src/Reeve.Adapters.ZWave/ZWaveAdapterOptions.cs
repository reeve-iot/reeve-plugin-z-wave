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
        IsValidHexKey(NetworkKeyS0) &&
        IsValidHexKey(NetworkKeyS2Unauthenticated) &&
        IsValidHexKey(NetworkKeyS2Authenticated) &&
        IsValidHexKey(NetworkKeyS2AccessControl);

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

    private static bool IsValidHexKey(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        if (value.Length != 32) return false;
        foreach (var c in value)
        {
            if (!IsHexDigit(c)) return false;
        }
        return true;
    }

    private static bool IsHexDigit(char c) =>
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
}
