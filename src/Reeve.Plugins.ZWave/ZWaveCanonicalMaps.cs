using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Values;

namespace Reeve.Plugins.ZWave;

internal static class ZWaveCanonicalMaps
{
    public static readonly IReadOnlyDictionary<int, string> LockStateMode = ValidateCanonical(
        new Dictionary<int, string>
        {
            [255] = LockStateTokens.Locked,
            [0] = LockStateTokens.Unlocked,
            [1] = LockStateTokens.Unlocked,
            [16] = LockStateTokens.Unlocked,
            [17] = LockStateTokens.Unlocked,
            [32] = LockStateTokens.Unlocked,
            [33] = LockStateTokens.Unlocked,
            [254] = LockStateTokens.Unknown,
        },
        LockStateTokens.All);

    public static readonly IReadOnlyDictionary<int, string> ClimateMode = ValidateCanonical(
        new Dictionary<int, string>
        {
            [0] = ClimateModeTokens.SystemOff,
            [1] = ClimateModeTokens.Heat,
            [2] = ClimateModeTokens.Cool,
            [3] = ClimateModeTokens.Auto,
            [6] = ClimateModeTokens.FanOnly,
            [7] = ClimateModeTokens.Heat,
            [8] = ClimateModeTokens.Dry,
            [10] = ClimateModeTokens.Auto,
            [11] = ClimateModeTokens.Heat,
            [12] = ClimateModeTokens.Cool,
        },
        ClimateModeTokens.All);

    public static readonly ValueMap<string> ClimateModeDiscovery = EnumTokenMap
        .Validated(ClimateModeTokens.All)
        .Map("off", ClimateModeTokens.SystemOff)
        .Map("system_off", ClimateModeTokens.SystemOff)
        .Map("heat", ClimateModeTokens.Heat)
        .Map("cool", ClimateModeTokens.Cool)
        .Map("auto", ClimateModeTokens.Auto)
        .Map("dry", ClimateModeTokens.Dry)
        .Map("fan_only", ClimateModeTokens.FanOnly)
        .Build();

    public static readonly ValueMap<string> LockStateDiscovery = EnumTokenMap
        .Validated(LockStateTokens.All)
        .Map("locked", LockStateTokens.Locked)
        .Map("unlocked", LockStateTokens.Unlocked)
        .Map("jammed", LockStateTokens.Jammed)
        .Build();

    public static string MapLockStateNumeric(int? raw) =>
        raw is { } mode && LockStateMode.TryGetValue(mode, out var token) ? token : LockStateTokens.Unknown;

    public static string? MapClimateModeNumeric(int raw) =>
        ClimateMode.TryGetValue(raw, out var token) ? token : null;

    private static IReadOnlyDictionary<int, string> ValidateCanonical(
        IReadOnlyDictionary<int, string> map, IReadOnlyCollection<string> canonicalTokens)
    {
        var allowed = new HashSet<string>(canonicalTokens, StringComparer.Ordinal);
        foreach (var (numeric, token) in map)
        {
            if (!allowed.Contains(token))
            {
                throw new InvalidOperationException(
                    $"Numeric {numeric} maps to '{token}', which is not a canonical token " +
                    $"(allowed: {string.Join(", ", allowed)}). The canonical side of a numeric→token table " +
                    "must be a *Tokens constant, never a vendor/typo value.");
            }
        }

        return map;
    }
}
