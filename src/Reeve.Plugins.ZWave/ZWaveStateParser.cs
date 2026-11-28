using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using Reeve.PluginAuthoring.Inbound;
using Reeve.PluginAuthoring.Units;

namespace Reeve.Plugins.ZWave;

public static class ZWaveStateParser
{
    public static CanonicalDevice? Parse(
        TypedDiscoveredDevice discovered,
        Guid id,
        string sourceId,
        string friendlyName,
        string rawPayload,
        bool online,
        DateTimeOffset? lastUpdateUtc)
    {
        ArgumentNullException.ThrowIfNull(discovered);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(rawPayload);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var payload = new VendorPayload(document.RootElement);

            return discovered switch
            {
                DiscoveredSwitchDevice sw => ParseSwitch(sw, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredSensorDevice sensor => ParseSensor(sensor, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredLockDevice lockDev => ParseLock(lockDev, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredClimateDevice climate => ParseClimate(climate, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredSmokeCoDetectorDevice detector => ParseSmokeCoDetector(detector, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredGasDetectorDevice gasDetector => ParseGasDetector(gasDetector, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                _ => null,
            };
        }
    }

    private static CanonicalDevice ParseSwitch(
        DiscoveredSwitchDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var channels = d.Channels
            .Select(c => (Channel: c, State: p.GetToggle(c.StateKey)))
            .Where(item => item.State.HasValue)
            .Select(item => new SwitchChannel(item.Channel.Index, item.State!.Value, item.Channel.Name))
            .ToList();

        var backlight = d.Backlight is { } bl ? p.GetToggle(bl.StateKey) : null;

        return new SwitchDevice(id, sourceId, friendlyName, online, ts, channels, backlight,
            PowerOnBehavior: null,
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p));
    }

    private static CanonicalDevice ParseSensor(
        DiscoveredSensorDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        return new SensorDevice(
            id, sourceId, friendlyName, online, ts,
            Temperature: ReadCelsiusOrNull(p, d.Temperature),
            Humidity: ReadDoubleOrNull(p, d.Humidity?.StateKey),
            Illuminance: ReadDoubleOrNull(p, d.Illuminance?.StateKey),
            Pressure: null,
            MotionDetected: d.MotionDetected is { } m ? p.GetToggle(m.StateKey) : null,
            BatteryLevel: ReadDoubleOrNull(p, d.BatteryLevel?.StateKey),
            BatteryLow: d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null,
            LinkQuality: null,
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p),
            ContactOpen: d.ContactOpen is { } co ? p.GetToggle(co.StateKey) : null,
            Co2: ReadDoubleOrNull(p, d.Co2?.StateKey),
            Voc: ReadDoubleOrNull(p, d.Voc?.StateKey),
            Pm1: ReadDoubleOrNull(p, d.Pm1?.StateKey),
            Pm25: ReadDoubleOrNull(p, d.Pm25?.StateKey),
            Pm10: ReadDoubleOrNull(p, d.Pm10?.StateKey),
            Formaldehyde: ReadDoubleOrNull(p, d.Formaldehyde?.StateKey),
            AirQualityIndex: null,
            SoilMoisture: ReadDoubleOrNull(p, d.SoilMoisture?.StateKey),
            Noise: ReadDoubleOrNull(p, d.Noise?.StateKey),
            UvIndex: ReadDoubleOrNull(p, d.UvIndex?.StateKey),
            Power: ReadDoubleOrNull(p, d.Power?.StateKey),
            Energy: PowerMetricConverters.EnergyToWattHours(ReadDoubleOrNull(p, d.Energy?.StateKey), d.Energy?.Unit),
            Voltage: ReadDoubleOrNull(p, d.Voltage?.StateKey),
            Current: ReadDoubleOrNull(p, d.Current?.StateKey),
            OccupancyDetected: d.OccupancyDetected is { } occ ? p.GetToggle(occ.StateKey) : null,
            PresenceDetected: null,
            LeakDetected: d.LeakDetected is { } leak ? p.GetToggle(leak.StateKey) : null,
            VibrationDetected: d.VibrationDetected is { } vib ? p.GetToggle(vib.StateKey) : null,
            TamperDetected: d.TamperDetected is { } tamp ? p.GetToggle(tamp.StateKey) : null,
            GasDetected: d.GasDetected is { } gas ? p.GetToggle(gas.StateKey) : null);
    }

    private static CanonicalDevice ParseLock(
        DiscoveredLockDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var lockState = ZWaveCanonicalMaps.MapLockStateNumeric(p.GetInt(d.LockState.StateKey));
        var batteryLevel = ReadDoubleOrNull(p, d.BatteryLevel?.StateKey);
        var batteryLow = d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null;

        return new LockDevice(id, sourceId, friendlyName, online, ts, lockState, batteryLevel, batteryLow,
            MapUnmappedOrNull(d.UnmappedProperties, p));
    }

    private static CanonicalDevice ParseClimate(
        DiscoveredClimateDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var builder = CanonicalDeviceBuilder.Climate(id, sourceId, friendlyName).Online(online).LastUpdated(ts);

        if (d.Mode is { } mode && p.GetInt(mode.StateKey) is { } rawMode)
        {
            builder.WithMode(ZWaveCanonicalMaps.MapClimateModeNumeric(rawMode));
        }

        builder.WithCurrentTemperatureCelsius(ReadCelsiusOrNull(p, d.CurrentTemperature));
        builder.WithTargetTemperatureCelsius(ReadCelsiusOrNull(p, d.TargetTemperature));

        return builder.Build();
    }

    private static double? ReadDoubleOrNull(VendorPayload p, string? key) =>
        key is null ? null : p.GetDouble(key);

    private static double? ReadCelsiusOrNull(VendorPayload p, DiscoveredNumericFeature? feature)
    {
        var value = ReadDoubleOrNull(p, feature?.StateKey);
        return value is { } reading && ZWaveCommandClassMapper.IsFahrenheit(feature)
            ? UnitConverters.FahrenheitToCelsius(reading)
            : value;
    }

    private static IReadOnlyList<CanonicalUnmappedProperty>? MapUnmappedOrNull(
        IReadOnlyCollection<DiscoveredUnmappedProperty>? properties, VendorPayload p)
    {
        if (properties is null || properties.Count == 0)
        {
            return null;
        }

        var result = new List<CanonicalUnmappedProperty>(properties.Count);
        foreach (var prop in properties)
        {
            if (!Enum.TryParse<UnmappedPropertyValueType>(prop.ValueType, ignoreCase: true, out var valueType))
            {
                valueType = UnmappedPropertyValueType.String;
            }

            result.Add(new CanonicalUnmappedProperty(
                prop.Key,
                valueType,
                p.GetString(prop.Key) ?? prop.CurrentValue,
                prop.DisplayName,
                prop.AllowedValues?.ToArray(),
                prop.IsControllable,
                prop.Unit,
                prop.Description));
        }

        return result;
    }

    private static CanonicalDevice ParseSmokeCoDetector(
        DiscoveredSmokeCoDetectorDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        bool? smokeDetected = null;
        bool? coDetected = null;
        string? alarmState = null;
        bool? endOfLife = null;
        bool? muted = null;
        bool? faultDetected = null;

        bool ReadDetection(DiscoveredToggleFeature slot)
        {
            var enriched = InterpretAlarmEventCode(p.GetInt(slot.StateKey));
            if (enriched.HasValue)
            {
                alarmState ??= enriched.Value.AlarmState;
                endOfLife ??= enriched.Value.EndOfLife;
                muted ??= enriched.Value.Muted;
                faultDetected ??= enriched.Value.FaultDetected;
                return enriched.Value.Detected;
            }

            return p.GetToggle(slot.StateKey) ?? false;
        }

        if (d.Smoke is { } smokeSlot)
            smokeDetected = ReadDetection(smokeSlot);
        if (d.CarbonMonoxide is { } coSlot)
            coDetected = ReadDetection(coSlot);

        var batteryLevel = ReadDoubleOrNull(p, d.BatteryLevel?.StateKey);

        return new SmokeCoDetectorDevice(
            id, sourceId, friendlyName, online, ts,
            SmokeDetected: smokeDetected,
            CoDetected: coDetected,
            CoPpm: null,
            BatteryLevel: batteryLevel,
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p),
            EndOfLife: endOfLife,
            FaultDetected: faultDetected,
            Muted: muted,
            Sensitivity: null,
            AlarmState: alarmState);
    }

    private static CanonicalDevice ParseGasDetector(
        DiscoveredGasDetectorDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        bool? gasDetected = null;
        string? alarmState = null;
        bool? endOfLife = null;
        bool? muted = null;
        bool? faultDetected = null;

        if (d.GasDetected is { } gasSlot)
        {
            var enriched = InterpretAlarmEventCode(p.GetInt(gasSlot.StateKey));
            if (enriched.HasValue)
            {
                gasDetected = enriched.Value.Detected;
                alarmState = enriched.Value.AlarmState;
                endOfLife = enriched.Value.EndOfLife;
                muted = enriched.Value.Muted;
                faultDetected = enriched.Value.FaultDetected;
            }
            else
            {
                gasDetected = p.GetToggle(gasSlot.StateKey) ?? false;
            }
        }

        var batteryLevel = ReadDoubleOrNull(p, d.BatteryLevel?.StateKey);

        return new GasDetectorDevice(
            id, sourceId, friendlyName, online, ts,
            GasDetected: gasDetected,
            GasConcentration: null,
            TestMode: d.TestMode is { } tm ? p.GetToggle(tm.StateKey) : null,
            BatteryLevel: batteryLevel,
            BatteryLow: d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null,
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p),
            EndOfLife: endOfLife,
            FaultDetected: faultDetected,
            Muted: muted,
            Sensitivity: null,
            AlarmState: alarmState);
    }

    internal static (bool Detected, string? AlarmState, bool? EndOfLife, bool? Muted, bool? FaultDetected)?
        InterpretAlarmEventCode(int? code)
    {
        if (code is null)
            return null;

        return code.Value switch
        {
            0x00 => (false, AlarmStateTokens.Normal, null, null, null),
            0x01 => (true,  AlarmStateTokens.Critical, null, null, null),
            0x02 => (true,  AlarmStateTokens.Critical, null, null, null),
            0x03 => (false, AlarmStateTokens.Warning, null, null, null),
            0x04 => (false, AlarmStateTokens.Warning, true, null, null),
            0x05 => (false, AlarmStateTokens.Warning, true, null, null),
            0x06 => (false, AlarmStateTokens.Normal, null, true, null),
            0x07 => (false, AlarmStateTokens.Warning, null, null, true),
            0x08 => (false, AlarmStateTokens.Warning, null, null, true),
            _    => (code.Value != 0, null, null, null, null),
        };
    }
}
