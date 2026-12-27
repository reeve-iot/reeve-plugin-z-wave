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
            Temperature: ReadDoubleOrNull(p, d.Temperature?.StateKey),
            Humidity: ReadDoubleOrNull(p, d.Humidity?.StateKey),
            Illuminance: ReadDoubleOrNull(p, d.Illuminance?.StateKey),
            Pressure: null,
            MotionDetected: d.MotionDetected is { } m ? p.GetToggle(m.StateKey) : null,
            BatteryLevel: ReadDoubleOrNull(p, d.BatteryLevel?.StateKey),
            BatteryLow: ReadToggleOrNull(p, d.BatteryLow),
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

        builder.WithCurrentTemperatureCelsius(ReadDoubleOrNull(p, d.CurrentTemperature?.StateKey));
        builder.WithTargetTemperatureCelsius(ReadDoubleOrNull(p, d.TargetTemperature?.StateKey));

        return builder.Build();
    }

    private static double? ReadDoubleOrNull(VendorPayload p, string? key) =>
        key is null ? null : p.GetDouble(key);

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
        var smokeDetected = ReadOnAnyEndpoint(p, d.Smoke, d.UnmappedProperties);
        var coDetected = ReadOnAnyEndpoint(p, d.CarbonMonoxide, d.UnmappedProperties);
        var alarm = AlarmDetails.Read(p, d.UnmappedProperties, AnyOf(smokeDetected, coDetected),
            ZWaveNotificationValues.SmokePrefix, ZWaveNotificationValues.CarbonMonoxidePrefix);

        return new SmokeCoDetectorDevice(
            id, sourceId, friendlyName, online, ts,
            SmokeDetected: smokeDetected,
            CoDetected: coDetected,
            CoPpm: null,
            BatteryLevel: ReadDoubleOrNull(p, d.BatteryLevel?.StateKey),
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p),
            EndOfLife: alarm.EndOfLife,
            FaultDetected: alarm.FaultDetected,
            Muted: alarm.Muted,
            Sensitivity: null,
            AlarmState: alarm.State);
    }

    private static CanonicalDevice ParseGasDetector(
        DiscoveredGasDetectorDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var gasDetected = AnyOf(
            ReadOnAnyEndpoint(p, d.GasDetected, d.UnmappedProperties),
            ReadOnAnyEndpoint(p, new DiscoveredToggleFeature(ZWaveNotificationValues.ToxicGas, "Toxic Gas", IsControllable: false), d.UnmappedProperties));
        var alarm = AlarmDetails.Read(p, d.UnmappedProperties, gasDetected, ZWaveNotificationValues.GasPrefix);

        return new GasDetectorDevice(
            id, sourceId, friendlyName, online, ts,
            GasDetected: gasDetected,
            GasConcentration: null,
            TestMode: ReadToggleOrNull(p, d.TestMode),
            BatteryLevel: ReadDoubleOrNull(p, d.BatteryLevel?.StateKey),
            BatteryLow: ReadToggleOrNull(p, d.BatteryLow),
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p),
            EndOfLife: alarm.EndOfLife,
            FaultDetected: alarm.FaultDetected,
            Muted: alarm.Muted,
            Sensitivity: null,
            AlarmState: alarm.State);
    }

    private static bool? ReadToggleOrNull(VendorPayload p, DiscoveredToggleFeature? feature) =>
        feature is null ? null : p.GetToggle(feature.StateKey);

    private static bool? ReadOnAnyEndpoint(
        VendorPayload p, DiscoveredToggleFeature? feature, IReadOnlyCollection<DiscoveredUnmappedProperty>? unmapped) =>
        feature is null ? null : AnyOf(KeysOnEveryEndpoint(feature.StateKey, unmapped).Select(p.GetToggle));

    private static IEnumerable<string> KeysOnEveryEndpoint(string key, IReadOnlyCollection<DiscoveredUnmappedProperty>? unmapped) =>
        [key, .. (unmapped ?? []).Select(property => property.Key).Where(other => ZWaveCommandClassMapper.IsEndpointReadingOf(key, other))];

    private static bool? AnyOf(params IEnumerable<bool?> readings)
    {
        var reported = readings.Where(reading => reading.HasValue).ToList();
        return reported.Count == 0 ? null : reported.Contains(true);
    }

    private sealed record AlarmDetails(string? State, bool? EndOfLife, bool? FaultDetected, bool? Muted)
    {
        private const int SmokeAlarmTest = 3;
        private const int GasAlarmTest = 5;
        private const int AlarmSilenced = 6;

        public static AlarmDetails Read(
            VendorPayload p, IReadOnlyCollection<DiscoveredUnmappedProperty>? unmapped, bool? detected, params string[] prefixes)
        {
            bool? Flag(string suffix) =>
                AnyOf(prefixes.SelectMany(prefix => KeysOnEveryEndpoint(prefix + suffix, unmapped)).Select(p.GetToggle));

            var alarmStatus = prefixes
                .SelectMany(prefix => KeysOnEveryEndpoint(prefix + ZWaveNotificationValues.AlarmStatusSuffix, unmapped)).Select(p.GetInt).ToList();
            var muted = AnyOf(alarmStatus.Select(status => status is { } code ? code == AlarmSilenced : (bool?)null));
            var testing = AnyOf(alarmStatus.Select(status => status is { } code ? code is SmokeAlarmTest or GasAlarmTest : (bool?)null));
            var endOfLife = Flag(ZWaveNotificationValues.EndOfLifeSuffix);
            var fault = AnyOf(Flag(ZWaveNotificationValues.TestFailedSuffix), Flag(ZWaveNotificationValues.InspectionSuffix), Flag(ZWaveNotificationValues.DustSuffix));

            var state = detected == true ? AlarmStateTokens.Critical
                : AnyOf(testing, endOfLife, fault) == true ? AlarmStateTokens.Warning
                : AnyOf(detected, testing, endOfLife, fault, muted) is not null ? AlarmStateTokens.Normal
                : null;
            return new AlarmDetails(state, endOfLife, fault, muted);
        }
    }
}
