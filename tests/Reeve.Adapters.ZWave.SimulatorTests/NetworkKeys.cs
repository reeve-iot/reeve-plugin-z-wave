using System.Security.Cryptography;

namespace Reeve.Adapters.ZWave.SimulatorTests;

public sealed class NetworkKeys
{
    private static readonly string[] VariableNames =
    [
        "ZWave__NetworkKeyS0",
        "ZWave__NetworkKeyS2Unauthenticated",
        "ZWave__NetworkKeyS2Authenticated",
        "ZWave__NetworkKeyS2AccessControl",
    ];

    public IReadOnlyDictionary<string, string> Variables { get; } =
        VariableNames.ToDictionary(name => name, _ => RandomNumberGenerator.GetHexString(32, lowercase: true));
}
