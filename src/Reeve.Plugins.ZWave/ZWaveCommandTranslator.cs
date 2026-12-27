using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Commands;
using Reeve.PluginAuthoring.Units;

namespace Reeve.Plugins.ZWave;

public static class ZWaveCommandTranslator
{
    private const string LockStateKey = "lock.lockState";
    private const string ClimateModeKey = "climate.mode";
    private const string ClimateTargetTemperatureKey = "climate.targetTemperature";
    private const string ClimateHeatingSetpointKey = "climate.heatingSetpoint";
    private const string ClimateCoolingSetpointKey = "climate.coolingSetpoint";

    private const string LockStateVendorKey = "lock_state";
    private const string SystemModeVendorKey = "system_mode";
    private const string SetpointVendorKey = "setpoint";

    public static IReadOnlyDictionary<string, object?> Translate(DeviceCommand command, TypedDiscoveredDevice discovered)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(discovered);

        var reader = new DeviceCommandReader(command);
        var wire = new Dictionary<string, object?>(StringComparer.Ordinal);

        switch (command.DeviceType)
        {
            case DeviceType.Switch when discovered is DiscoveredSwitchDevice switchDevice:
                foreach (var channel in switchDevice.Channels)
                {
                    if (reader.GetToggle($"switch.channels[{channel.Index}].isOn") is { } isOn)
                    {
                        wire[channel.StateKey] = isOn;
                    }
                }
                break;
            case DeviceType.Lock when discovered is DiscoveredLockDevice lockDev:
                TranslateLock(reader, lockDev, wire);
                break;
            case DeviceType.Climate when discovered is DiscoveredClimateDevice climate:
                TranslateClimate(reader, climate, wire);
                break;

            default:
                throw new InvalidOperationException(
                    $"The Z-Wave plugin cannot control this device as a {command.DeviceType}. It controls switches, door locks and thermostats.");
        }

        if (wire.Count == 0)
        {
            throw new InvalidOperationException("The command names no capability that the Z-Wave device can set.");
        }

        return wire;
    }

    private static void TranslateLock(DeviceCommandReader reader, DiscoveredLockDevice d, Dictionary<string, object?> wire)
    {
        if (reader.GetToken(LockStateKey) is { } token)
        {
            wire[ResolveVendorKey(d.LockState, LockStateVendorKey)] = LockStateToWire(token);
        }
    }

    private static void TranslateClimate(DeviceCommandReader reader, DiscoveredClimateDevice d, Dictionary<string, object?> wire)
    {
        if (d.Mode is { } mode && reader.GetToken(ClimateModeKey) is { } token)
        {
            wire[ResolveVendorKey(mode, SystemModeVendorKey)] = ClimateModeToWire(token);
        }

        if (d.TargetTemperature is { } target && reader.GetNumber(ClimateTargetTemperatureKey) is { } targetValue)
        {
            wire[ResolveVendorKey(target, SetpointVendorKey)] = ToDeviceTemperature(target, targetValue);
        }

        if (d.HeatingSetpoint is { } heating && reader.GetNumber(ClimateHeatingSetpointKey) is { } heatingValue)
        {
            wire[heating.StateKey] = ToDeviceTemperature(heating, heatingValue);
        }
        if (d.CoolingSetpoint is { } cooling && reader.GetNumber(ClimateCoolingSetpointKey) is { } coolingValue)
        {
            wire[cooling.StateKey] = ToDeviceTemperature(cooling, coolingValue);
        }
    }

    private static double ToDeviceTemperature(DiscoveredNumericFeature feature, double celsius) =>
        ZWaveCommandClassMapper.IsFahrenheit(feature.Unit)
            ? Math.Round(UnitConverters.CelsiusToFahrenheit(celsius), 1)
            : celsius;

    private static string ResolveVendorKey(DiscoveredEnumFeature feature, string fallback) =>
        string.IsNullOrEmpty(feature.StateKey) ? fallback : feature.StateKey;

    private static string ResolveVendorKey(DiscoveredNumericFeature feature, string fallback) =>
        string.IsNullOrEmpty(feature.StateKey) ? fallback : feature.StateKey;

    private static readonly IReadOnlyDictionary<string, int> LockStateReverseMap = ValidateCanonical(
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [LockStateTokens.Locked] = 255,
            [LockStateTokens.Unlocked] = 0,
        },
        LockStateTokens.All);

    private static readonly IReadOnlyDictionary<string, int> ClimateModeReverseMap = ValidateCanonical(
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [ClimateModeTokens.SystemOff] = 0,
            [ClimateModeTokens.Heat] = 1,
            [ClimateModeTokens.Cool] = 2,
            [ClimateModeTokens.Auto] = 3,
            [ClimateModeTokens.FanOnly] = 6,
            [ClimateModeTokens.Dry] = 8,
        },
        ClimateModeTokens.All);

    private static int LockStateToWire(string token) => ToWire(LockStateReverseMap, token, "lock.lockState");

    private static int ClimateModeToWire(string token) => ToWire(ClimateModeReverseMap, token, "climate.mode");

    private static int ToWire(IReadOnlyDictionary<string, int> reverse, string token, string capability) =>
        reverse.TryGetValue(token, out var ordinal)
            ? ordinal
            : throw new FormatException(
                $"Canonical token '{token}' has no Z-Wave wire ordinal for '{capability}' " +
                $"(declared inputs: {string.Join(", ", reverse.Keys)}). Reported-only tokens (e.g. lock " +
                "'unknown'/'jammed') are never commanded.");

    private static IReadOnlyDictionary<string, int> ValidateCanonical(
        IReadOnlyDictionary<string, int> map, IReadOnlyCollection<string> canonicalTokens)
    {
        var allowed = new HashSet<string>(canonicalTokens, StringComparer.Ordinal);
        foreach (var (token, ordinal) in map)
        {
            if (!allowed.Contains(token))
            {
                throw new InvalidOperationException(
                    $"Token '{token}' (→ {ordinal}) is not a canonical token " +
                    $"(allowed: {string.Join(", ", allowed)}). The canonical side of a token→wire table " +
                    "must be a *Tokens constant, never a vendor/typo value.");
            }
        }

        return map;
    }
}
