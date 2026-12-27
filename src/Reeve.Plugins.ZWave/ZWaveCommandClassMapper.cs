using System.Globalization;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Units;
using Reeve.PluginAuthoring.Values;

namespace Reeve.Plugins.ZWave;

public static class ZWaveCommandClassMapper
{
    public static class CommandClassIds
    {
        public const int SwitchBinary = 0x25;
        public const int SwitchMultilevel = 0x26;
        public const int ColorSwitch = 0x33;
        public const int ThermostatSetpoint = 0x43;
        public const int ThermostatMode = 0x40;
        public const int SensorMultilevel = 0x31;
        public const int Meter = 0x32;
        public const int Notification = 0x71;
        public const int BinarySensor = 0x30;
        public const int Battery = 0x80;
        public const int DoorLock = 0x62;
        public const int CentralScene = 0x5B;
    }

    public static class CentralSceneKeyAttributes
    {
        public const int KeyPressed = 0x00;
        public const int KeyReleased = 0x01;
        public const int KeyHeldDown = 0x02;
        public const int KeyPressed2x = 0x03;
        public const int KeyPressed3x = 0x04;
    }

    public static class SensorMultilevelTypes
    {
        public const string AirTemperature = "Air temperature";
        public const string Humidity = "Humidity";
        public const string Illuminance = "Illuminance";
    }

    public static string? CanonicalSensorKeyFor(string zwaveName)
    {
        if (string.Equals(zwaveName, SensorMultilevelTypes.AirTemperature, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(zwaveName, "temperature", StringComparison.OrdinalIgnoreCase))
            return "temperature";
        if (string.Equals(zwaveName, SensorMultilevelTypes.Humidity, StringComparison.OrdinalIgnoreCase))
            return "humidity";
        if (string.Equals(zwaveName, SensorMultilevelTypes.Illuminance, StringComparison.OrdinalIgnoreCase))
            return "illuminance";

        if (string.Equals(zwaveName, "power", StringComparison.OrdinalIgnoreCase))
            return "power";
        if (string.Equals(zwaveName, "voltage", StringComparison.OrdinalIgnoreCase))
            return "voltage";
        if (string.Equals(zwaveName, "current", StringComparison.OrdinalIgnoreCase))
            return "current";
        if (string.Equals(zwaveName, "ultraviolet", StringComparison.OrdinalIgnoreCase))
            return "ultraviolet";
        if (string.Equals(zwaveName, "loudness", StringComparison.OrdinalIgnoreCase))
            return "loudness";

        if (zwaveName.Contains("carbon dioxide", StringComparison.OrdinalIgnoreCase))
            return "co2";
        if (zwaveName.Contains("volatile organic", StringComparison.OrdinalIgnoreCase))
            return "voc";
        if (zwaveName.Contains("formaldehyde", StringComparison.OrdinalIgnoreCase))
            return "formaldehyde";
        if (zwaveName.Contains("particulate matter", StringComparison.OrdinalIgnoreCase))
        {
            if (zwaveName.Contains("2.5", StringComparison.Ordinal))
                return "pm25";
            if (zwaveName.Contains("10", StringComparison.Ordinal))
                return "pm10";
            return "pm1";
        }
        if (zwaveName.Contains("soil humidity", StringComparison.OrdinalIgnoreCase) ||
            zwaveName.Contains("soil moisture", StringComparison.OrdinalIgnoreCase))
            return "soil_moisture";

        return null;
    }

    public static string? CanonicalMeterKeyFor(string? zwaveScaleName)
    {
        if (string.IsNullOrWhiteSpace(zwaveScaleName))
            return null;

        if (zwaveScaleName.EndsWith("_Produced", StringComparison.OrdinalIgnoreCase))
            return CanonicalMeterKeyFor(zwaveScaleName[..^"_Produced".Length]) is { } consumed ? consumed + ProducedSuffix : null;

        if (zwaveScaleName.Contains("kWh", StringComparison.OrdinalIgnoreCase))
            return "energy";

        if (zwaveScaleName.Contains("kVAh", StringComparison.OrdinalIgnoreCase) ||
            zwaveScaleName.Contains("kVarh", StringComparison.OrdinalIgnoreCase) ||
            zwaveScaleName.Contains("kVar", StringComparison.OrdinalIgnoreCase) ||
            zwaveScaleName.Contains("Power Factor", StringComparison.OrdinalIgnoreCase) ||
            zwaveScaleName.Contains("PowerFactor", StringComparison.OrdinalIgnoreCase) ||
            zwaveScaleName.Contains("pulse", StringComparison.OrdinalIgnoreCase))
            return null;

        if (zwaveScaleName.Contains("_W_", StringComparison.OrdinalIgnoreCase) ||
            EndsWithUnit(zwaveScaleName, "W"))
            return "power";

        if (zwaveScaleName.Contains("_V_", StringComparison.OrdinalIgnoreCase) ||
            EndsWithUnit(zwaveScaleName, "V"))
            return "voltage";

        if (zwaveScaleName.Contains("_A_", StringComparison.OrdinalIgnoreCase) ||
            EndsWithUnit(zwaveScaleName, "A"))
            return "current";

        return null;
    }

    private static bool EndsWithUnit(string scaleName, string unit) =>
        string.Equals(scaleName, unit, StringComparison.OrdinalIgnoreCase) ||
        scaleName.EndsWith("_" + unit, StringComparison.OrdinalIgnoreCase) ||
        scaleName.EndsWith("_" + unit + "_Consumed", StringComparison.OrdinalIgnoreCase);

    private const string ProducedSuffix = "_produced";

    public sealed record MappedFeature(
        string FeatureKey,
        object? Value,
        string? Unit,
        string? DeviceCategory);

    public static MappedFeature? TryMap(ZwaveValueUpdateEnvelope envelope, TypedDiscoveredDevice? device = null)
    {
        if (!CarriesState(envelope) || (envelope.CommandClass == CommandClassIds.SwitchBinary && !IsBooleanValue(envelope.Value)))
        {
            return null;
        }

        var mapped = envelope.CommandClass switch
        {
            CommandClassIds.SwitchBinary => MapSwitchBinary(envelope),
            CommandClassIds.SwitchMultilevel => MapSwitchMultilevel(envelope),
            CommandClassIds.ColorSwitch => MapColorSwitch(envelope),
            CommandClassIds.ThermostatSetpoint => MapThermostatSetpoint(envelope),
            CommandClassIds.ThermostatMode => MapThermostatMode(envelope),
            CommandClassIds.SensorMultilevel => MapSensorMultilevel(envelope),
            CommandClassIds.Meter => MapMeter(envelope),
            CommandClassIds.Notification => MapNotification(envelope),
            CommandClassIds.BinarySensor => MapBinarySensor(envelope),
            CommandClassIds.Battery => MapBattery(envelope),
            CommandClassIds.DoorLock => MapDoorLock(envelope),
            _ => null
        };
        if (mapped is not null && envelope.CommandClass == CommandClassIds.SwitchBinary &&
            mapped.FeatureKey == "state" && envelope.Endpoint is > 0 &&
            device is DiscoveredSwitchDevice { Channels: var channels } &&
            channels.Any(channel => channel.StateKey == $"state_ep{envelope.Endpoint.Value}"))
        {
            return mapped with { FeatureKey = $"state_ep{envelope.Endpoint.Value}" };
        }
        if (mapped is not null && envelope.Endpoint is > 0 && EndpointKey(mapped.FeatureKey, envelope.Endpoint.Value) is var endpointKey &&
            device?.UnmappedProperties?.Any(property => property.Key == endpointKey) == true)
        {
            return mapped with { FeatureKey = endpointKey };
        }
        return mapped;
    }

    internal static bool CarriesState(ZwaveValueUpdateEnvelope envelope) => envelope.CommandClass switch
    {
        CommandClassIds.SwitchBinary or CommandClassIds.SwitchMultilevel => envelope.Property == "currentValue",
        CommandClassIds.ColorSwitch => envelope is { Property: "currentColor", PropertyKey: not null },
        CommandClassIds.DoorLock => envelope.Property == "currentMode",
        CommandClassIds.ThermostatMode => envelope.Property == "mode",
        CommandClassIds.ThermostatSetpoint => envelope.Property == "setpoint",
        CommandClassIds.Battery => envelope.Property is "level" or "isLow",
        _ => true,
    };

    private static string ChannelName(int endpoint, IEnumerable<ZwaveNodeValueDescriptor> values)
    {
        return values.Select(v => v.EndpointLabel).FirstOrDefault(label => !string.IsNullOrWhiteSpace(label)) ?? $"Channel {endpoint}";
    }

    private static bool IsBooleanValue(object? value) => value switch
    {
        bool => true,
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False } => true,
        _ => false
    };

    public static (string EventType, Reeve.Contracts.DeviceEventPayload Payload) MapZWaveCentralSceneToEvent(
        string? sceneNumber, object? keyAttribute)
    {
        int? buttonIndex = TryCoerceInt(sceneNumber, out var sceneNum) ? sceneNum : null;

        if (!TryCoerceInt(keyAttribute, out var key))
        {
            return (Reeve.Contracts.DeviceEventTypeTokens.Raw,
                new Reeve.Contracts.DeviceEventPayload(ButtonIndex: buttonIndex, Raw: DescribeRaw(sceneNumber, keyAttribute)));
        }

        return key switch
        {
            CentralSceneKeyAttributes.KeyPressed => (Reeve.Contracts.DeviceEventTypeTokens.ButtonSingleClick,
                new Reeve.Contracts.DeviceEventPayload(ButtonIndex: buttonIndex, ClickCount: 1)),
            CentralSceneKeyAttributes.KeyPressed2x => (Reeve.Contracts.DeviceEventTypeTokens.ButtonDoubleClick,
                new Reeve.Contracts.DeviceEventPayload(ButtonIndex: buttonIndex, ClickCount: 2)),
            CentralSceneKeyAttributes.KeyPressed3x => (Reeve.Contracts.DeviceEventTypeTokens.ButtonTripleClick,
                new Reeve.Contracts.DeviceEventPayload(ButtonIndex: buttonIndex, ClickCount: 3)),
            CentralSceneKeyAttributes.KeyHeldDown => (Reeve.Contracts.DeviceEventTypeTokens.ButtonHold,
                new Reeve.Contracts.DeviceEventPayload(ButtonIndex: buttonIndex)),
            CentralSceneKeyAttributes.KeyReleased => (Reeve.Contracts.DeviceEventTypeTokens.ButtonRelease,
                new Reeve.Contracts.DeviceEventPayload(ButtonIndex: buttonIndex)),
            _ => (Reeve.Contracts.DeviceEventTypeTokens.Raw,
                new Reeve.Contracts.DeviceEventPayload(ButtonIndex: buttonIndex, Raw: DescribeRaw(sceneNumber, keyAttribute))),
        };
    }

    private static string DescribeRaw(string? sceneNumber, object? keyAttribute)
    {
        var sceneText = string.IsNullOrWhiteSpace(sceneNumber) ? "?" : sceneNumber.Trim();
        var keyText = keyAttribute switch
        {
            null => "?",
            System.Text.Json.JsonElement je => je.ToString(),
            _ => Convert.ToString(keyAttribute, CultureInfo.InvariantCulture) ?? "?"
        };
        return $"scene_{sceneText}_key_{keyText}";
    }

    private static bool TryCoerceInt(object? value, out int result)
    {
        result = 0;
        switch (value)
        {
            case null:
                return false;
            case int i:
                result = i;
                return true;
            case long l:
                result = (int)l;
                return true;
            case double d:
                result = (int)d;
                return true;
            case string s:
                return int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
            case System.Text.Json.JsonElement je:
                if (je.ValueKind == System.Text.Json.JsonValueKind.Number && je.TryGetInt32(out result))
                    return true;
                if (je.ValueKind == System.Text.Json.JsonValueKind.String)
                    return int.TryParse(je.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
                return false;
            default:
                return false;
        }
    }

    private static string EndpointKey(string featureKey, int endpoint) => $"{featureKey}_ep{endpoint}";

    internal static bool IsEndpointReadingOf(string featureKey, string key) =>
        key.StartsWith(featureKey + "_ep", StringComparison.Ordinal);

    public static TypedDiscoveredDevice ClassifyDiscoveredDevice(string sourceId, string friendlyName, IReadOnlyList<ZwaveNodeValueDescriptor> values)
    {
        var mainEndpoints = values
            .Where(value => TypedKeyFor(value) is not null)
            .GroupBy(value => TypedKeyFor(value)!)
            .ToDictionary(readings => readings.Key, readings => readings.Min(value => value.Endpoint ?? 0));
        bool OnAnotherEndpoint(ZwaveNodeValueDescriptor value) =>
            TypedKeyFor(value) is { } key && (value.Endpoint ?? 0) != mainEndpoints[key];

        var device = ClassifyMainReadings(sourceId, friendlyName, values.Where(value => !OnAnotherEndpoint(value)).ToList());
        if (device is DiscoveredSwitchDevice) return device;

        DiscoveredUnmappedProperty[] extra = [.. ProducedReadings(values.Where(value => !OnAnotherEndpoint(value))), .. EndpointReadings(values.Where(OnAnotherEndpoint))];
        return extra.Length == 0 ? device : device with { UnmappedProperties = [.. device.UnmappedProperties ?? [], .. extra] };
    }

    private static string? TypedKeyFor(ZwaveNodeValueDescriptor value) => value.CommandClass switch
    {
        CommandClassIds.SensorMultilevel => CanonicalSensorKeyFor(value.PropertyKey ?? value.Property),
        CommandClassIds.Meter => CanonicalMeterKeyFor(MeterScaleName(value)),
        CommandClassIds.Notification => ZWaveNotificationValues.KeyFor(value.Property, value.PropertyKey),
        CommandClassIds.BinarySensor => BinarySensorKeyFor(value.Property),
        CommandClassIds.SwitchMultilevel or CommandClassIds.ColorSwitch or CommandClassIds.ThermostatMode or CommandClassIds.ThermostatSetpoint
            or CommandClassIds.DoorLock or CommandClassIds.Battery => MapDescriptor(value)?.FeatureKey,
        _ => null,
    };

    private static MappedFeature? MapDescriptor(ZwaveNodeValueDescriptor value) => TryMap(new ZwaveValueUpdateEnvelope(
        string.Empty, 0, value.CommandClassName, value.CommandClass, value.Endpoint, value.Property, value.PropertyKey,
        value.CurrentValue, value.Unit, default, 0, value.PropertyKeyName));

    private static string MeterScaleName(ZwaveNodeValueDescriptor value) =>
        value.PropertyKeyName ?? value.Label ?? value.PropertyKey ?? value.Property;

    private static IEnumerable<DiscoveredUnmappedProperty> ProducedReadings(IEnumerable<ZwaveNodeValueDescriptor> values) => values
        .Where(value => value.CommandClass == CommandClassIds.Meter && TypedKeyFor(value)?.EndsWith(ProducedSuffix, StringComparison.Ordinal) == true)
        .Select(value => new DiscoveredUnmappedProperty(
            TypedKeyFor(value)!, value.Label ?? MeterScaleName(value), IsControllable: false, ValueType: "number", Unit: value.Unit ?? MapDescriptor(value)?.Unit));

    private static IEnumerable<DiscoveredUnmappedProperty> EndpointReadings(IEnumerable<ZwaveNodeValueDescriptor> values) => values
        .Select(value => (Key: EndpointKey(TypedKeyFor(value)!, value.Endpoint ?? 0), Value: value, Unit: UnitOf(value)))
        .DistinctBy(reading => reading.Key)
        .Select(reading => new DiscoveredUnmappedProperty(
            reading.Key,
            $"{ReadingName(reading.Value)} ({reading.Value.EndpointLabel ?? $"endpoint {reading.Value.Endpoint ?? 0}"})",
            IsControllable: false,
            ValueType: IsFlag(reading.Value) ? "boolean" : "number",
            Unit: reading.Unit));

    private static bool IsFlag(ZwaveNodeValueDescriptor value) =>
        value.CommandClass == CommandClassIds.BinarySensor
        || (value.CommandClass == CommandClassIds.Notification && !TypedKeyFor(value)!.EndsWith(ZWaveNotificationValues.AlarmStatusSuffix, StringComparison.Ordinal));

    private static string? UnitOf(ZwaveNodeValueDescriptor value) =>
        HasCanonicalUnit(TypedKeyFor(value)!, value.Unit) ? MapDescriptor(value)?.Unit : value.Unit;

    private static string ReadingName(ZwaveNodeValueDescriptor value) =>
        value.CommandClass == CommandClassIds.Notification ? value.PropertyKey ?? value.Property : value.Label ?? value.PropertyKeyName ?? value.Property;

    private static TypedDiscoveredDevice ClassifyMainReadings(string sourceId, string friendlyName, IReadOnlyList<ZwaveNodeValueDescriptor> values)
    {
        var batteryLow = values.Any(v => v.CommandClass == CommandClassIds.Battery && v.Property == "level")
            ? new DiscoveredToggleFeature(BatteryLowKey, "Battery Low", IsControllable: false)
            : null;
        var ccIds = values.Select(v => v.CommandClass).ToHashSet();

        if (ccIds.Contains(CommandClassIds.SwitchMultilevel) || ccIds.Contains(CommandClassIds.ColorSwitch))
        {
            var state = new DiscoveredToggleFeature("state", "State", IsControllable: false);
            DiscoveredNumericFeature? brightness = null;
            if (ccIds.Contains(CommandClassIds.SwitchMultilevel))
            {
                brightness = new DiscoveredNumericFeature(
                    "brightness", "Brightness", IsControllable: false,
                    MinValue: UnitConverters.VendorBrightnessToPercent(0, ZWaveBrightnessVendorMax),
                    MaxValue: UnitConverters.VendorBrightnessToPercent(ZWaveBrightnessVendorMax, ZWaveBrightnessVendorMax),
                    Step: null, Unit: null);
            }
            DiscoveredColorFeature? color = ccIds.Contains(CommandClassIds.ColorSwitch)
                ? new DiscoveredColorFeature("color_red", "color_green", "color_blue", "Color", IsControllable: false)
                : null;
            return new DiscoveredLightDevice(sourceId, friendlyName, null, state, brightness, ColorTemperature: null, Color: color);
        }

        if (ccIds.Contains(CommandClassIds.DoorLock))
        {
            return new DiscoveredLockDevice(sourceId, friendlyName, null,
                LockState: MapEnum("lock_state", "Lock State", new[] { "locked", "unlocked" }, ZWaveCanonicalMaps.LockStateDiscovery)
                    ?? new DiscoveredEnumFeature("lock_state", "Lock State", IsControllable: true, AllowedValues: new[] { LockStateTokens.Locked, LockStateTokens.Unlocked }),
                BatteryLevel: ccIds.Contains(CommandClassIds.Battery)
                    ? new DiscoveredNumericFeature("battery", "Battery Level", IsControllable: false, MinValue: 0, MaxValue: 100, Step: 1, Unit: "%")
                    : null,
                BatteryLow: batteryLow);
        }

        if (ccIds.Contains(CommandClassIds.ThermostatSetpoint))
        {
            var setpoints = values
                .Where(v => v.CommandClass == CommandClassIds.ThermostatSetpoint && v.PropertyKey is not null)
                .ToList();
            var heatingType = PickSetpointType(setpoints, HeatingSetpointType, "Heating");
            var coolingType = PickSetpointType(setpoints, CoolingSetpointType, "Cooling");
            var targetType = heatingType ?? coolingType ?? setpoints.FirstOrDefault()?.PropertyKey;
            string SetpointUnit(string? setpointType) => TemperatureUnit(values.Where(v =>
                v.CommandClass == CommandClassIds.ThermostatSetpoint && (setpointType is null || v.PropertyKey == setpointType)));

            return new DiscoveredClimateDevice(sourceId, friendlyName, null,
                CurrentTemperature: new DiscoveredNumericFeature("temperature", "Current Temperature", IsControllable: false,
                    Unit: CelsiusUnit),
                TargetTemperature: new DiscoveredNumericFeature(targetType is null ? GenericSetpointKey : SetpointKeyFor(targetType),
                    "Target Temperature", IsControllable: targetType is not null, Unit: SetpointUnit(targetType)),
                Mode: MapEnum("system_mode", "System Mode", new[] { "heat", "cool", "off", "auto" }, ZWaveCanonicalMaps.ClimateModeDiscovery),
                HeatingSetpoint: heatingType is null ? null
                    : new DiscoveredNumericFeature(SetpointKeyFor(heatingType), "Heating Setpoint", IsControllable: true, Unit: SetpointUnit(heatingType)),
                CoolingSetpoint: coolingType is null ? null
                    : new DiscoveredNumericFeature(SetpointKeyFor(coolingType), "Cooling Setpoint", IsControllable: true, Unit: SetpointUnit(coolingType)));
        }

        if (ccIds.Contains(CommandClassIds.SwitchBinary))
        {
            var endpointChannels = values
                .Where(v => v.CommandClass == CommandClassIds.SwitchBinary && v.Endpoint is > 0)
                .GroupBy(v => v.Endpoint!.Value)
                .OrderBy(g => g.Key)
                .Select(g => new DiscoveredSwitchChannel(
                    g.Key,
                    ChannelName(g.Key, g),
                    $"state_ep{g.Key}",
                    IsControllable: g.Any(v => v.Writable))
                {
                    SourceId = g.Key.ToString(System.Globalization.CultureInfo.InvariantCulture)
                })
                .ToArray();
            if (endpointChannels.Length > 0)
            {
                return new DiscoveredSwitchDevice(sourceId, friendlyName, null, Channels: endpointChannels);
            }

            return new DiscoveredSwitchDevice(sourceId, friendlyName, null,
                Channels: new[] { new DiscoveredSwitchChannel(1, "Switch", "state", IsControllable: true) });
        }

        bool HasNotification(Func<string, bool> isType) =>
            values.Any(v => v.CommandClass == CommandClassIds.Notification && isType(v.Property));

        if (ccIds.Contains(CommandClassIds.Notification) || ccIds.Contains(CommandClassIds.BinarySensor))
        {
            var hasSmokeNotification = HasNotification(ZWaveNotificationValues.IsSmokeAlarm);
            var hasCoNotification = HasNotification(ZWaveNotificationValues.IsCarbonMonoxideAlarm);
            var hasSmoke = hasSmokeNotification || HasBinarySensor(values, BinarySmokeKey);
            var hasCo = hasCoNotification || HasBinarySensor(values, BinaryCarbonMonoxideKey);

            if (hasSmoke || hasCo)
            {
                var batteryLevel = ccIds.Contains(CommandClassIds.Battery)
                    ? new DiscoveredNumericFeature("battery", "Battery Level", IsControllable: false, MinValue: 0, MaxValue: 100, Step: 1, Unit: "%")
                    : null;

                var enrichmentKey = hasSmoke ? ZWaveNotificationValues.SmokePrefix : ZWaveNotificationValues.CarbonMonoxidePrefix;

                return new DiscoveredSmokeCoDetectorDevice(
                    sourceId, friendlyName, null,
                    Smoke: hasSmoke
                        ? new DiscoveredToggleFeature(hasSmokeNotification ? ZWaveNotificationValues.Smoke : BinarySmokeKey, "Smoke Detected", IsControllable: false)
                        : null,
                    CarbonMonoxide: hasCo
                        ? new DiscoveredToggleFeature(hasCoNotification ? ZWaveNotificationValues.CarbonMonoxide : BinaryCarbonMonoxideKey, "CO Detected", IsControllable: false)
                        : null,
                    BatteryLevel: batteryLevel,
                    BatteryLow: batteryLow,
                    EndOfLife: new DiscoveredToggleFeature($"{enrichmentKey}_end_of_life", "End of Life", IsControllable: false),
                    FaultDetected: new DiscoveredToggleFeature($"{enrichmentKey}_fault", "Fault Detected", IsControllable: false),
                    Muted: new DiscoveredToggleFeature($"{enrichmentKey}_muted", "Alarm Muted", IsControllable: false),
                    Sensitivity: null,
                    AlarmState: new DiscoveredEnumFeature($"{enrichmentKey}_alarm_state", "Alarm State",
                        IsControllable: false, AllowedValues: AlarmStateTokens.All));
            }
        }

        if (ccIds.Contains(CommandClassIds.Notification))
        {
            if (HasNotification(ZWaveNotificationValues.IsGasAlarm))
            {
                var batteryLevel = ccIds.Contains(CommandClassIds.Battery)
                    ? new DiscoveredNumericFeature("battery", "Battery Level", IsControllable: false, MinValue: 0, MaxValue: 100, Step: 1, Unit: "%")
                    : null;

                return new DiscoveredGasDetectorDevice(
                    sourceId, friendlyName, null,
                    GasDetected: new DiscoveredToggleFeature("gas", "Gas Detected", IsControllable: false),
                    GasConcentration: null,
                    BatteryLevel: batteryLevel,
                    BatteryLow: batteryLow,
                    EndOfLife: new DiscoveredToggleFeature("gas_end_of_life", "End of Life", IsControllable: false),
                    FaultDetected: new DiscoveredToggleFeature("gas_fault", "Fault Detected", IsControllable: false),
                    Muted: new DiscoveredToggleFeature("gas_muted", "Alarm Muted", IsControllable: false),
                    Sensitivity: null,
                    AlarmState: new DiscoveredEnumFeature("gas_alarm_state", "Alarm State",
                        IsControllable: false, AllowedValues: AlarmStateTokens.All));
            }
        }

        if (ccIds.Contains(CommandClassIds.SensorMultilevel) || ccIds.Contains(CommandClassIds.BinarySensor) ||
            ccIds.Contains(CommandClassIds.Notification) || ccIds.Contains(CommandClassIds.Meter))
        {
            bool HasSensorKey(string canonicalKey) => values.Any(v =>
                v.CommandClass == CommandClassIds.SensorMultilevel &&
                CanonicalSensorKeyFor(v.PropertyKey ?? v.Property) == canonicalKey &&
                HasCanonicalUnit(canonicalKey, v.Unit));

            DiscoveredToggleFeature? Toggle(string? notificationKey, string? binarySensorKey, string displayName)
            {
                var hasNotification = notificationKey is not null && values.Any(v =>
                    v.CommandClass == CommandClassIds.Notification &&
                    ZWaveNotificationValues.KeyFor(v.Property, v.PropertyKey) == notificationKey);
                if (hasNotification) return new DiscoveredToggleFeature(notificationKey!, displayName, IsControllable: false);
                return binarySensorKey is not null && HasBinarySensor(values, binarySensorKey)
                    ? new DiscoveredToggleFeature(binarySensorKey, displayName, IsControllable: false)
                    : null;
            }

            bool HasMeterKey(string canonicalKey) => values.Any(v =>
                v.CommandClass == CommandClassIds.Meter &&
                CanonicalMeterKeyFor(MeterScaleName(v)) == canonicalKey);

            bool hasPower = HasSensorKey("power") || HasMeterKey("power");
            bool hasVoltage = HasSensorKey("voltage") || HasMeterKey("voltage");
            bool hasCurrent = HasSensorKey("current") || HasMeterKey("current");
            bool hasEnergy = HasMeterKey("energy");

            return new DiscoveredSensorDevice(sourceId, friendlyName, null,
                Temperature: HasSensorKey("temperature")
                    ? new DiscoveredNumericFeature("temperature", "Temperature", IsControllable: false,
                        Unit: CelsiusUnit)
                    : null,
                Humidity: HasSensorKey("humidity")
                    ? new DiscoveredNumericFeature("humidity", "Humidity", IsControllable: false, Unit: "%")
                    : null,
                Illuminance: HasSensorKey("illuminance")
                    ? new DiscoveredNumericFeature("illuminance", "Illuminance", IsControllable: false, Unit: "lx")
                    : null,
                MotionDetected: Toggle(ZWaveNotificationValues.Motion, BinaryMotionKey, "Motion Detected"),
                BatteryLevel: ccIds.Contains(CommandClassIds.Battery)
                    ? new DiscoveredNumericFeature("battery", "Battery Level", IsControllable: false, MinValue: 0, MaxValue: 100, Step: 1, Unit: "%")
                    : null,
                BatteryLow: batteryLow,
                ContactOpen: Toggle(ZWaveNotificationValues.Contact, BinaryContactKey, "Contact Open"),
                Co2: HasSensorKey("co2")
                    ? new DiscoveredNumericFeature("co2", "Carbon Dioxide", IsControllable: false, Unit: "ppm")
                    : null,
                Voc: HasSensorKey("voc")
                    ? new DiscoveredNumericFeature("voc", "VOC Level", IsControllable: false, Unit: "µg/m³")
                    : null,
                Pm1: HasSensorKey("pm1")
                    ? new DiscoveredNumericFeature("pm1", "PM1", IsControllable: false, Unit: "µg/m³")
                    : null,
                Pm25: HasSensorKey("pm25")
                    ? new DiscoveredNumericFeature("pm25", "PM2.5", IsControllable: false, Unit: "µg/m³")
                    : null,
                Pm10: HasSensorKey("pm10")
                    ? new DiscoveredNumericFeature("pm10", "PM10", IsControllable: false, Unit: "µg/m³")
                    : null,
                Formaldehyde: HasSensorKey("formaldehyde")
                    ? new DiscoveredNumericFeature("formaldehyde", "Formaldehyde", IsControllable: false, Unit: "µg/m³")
                    : null,
                AirQualityIndex: null,
                SoilMoisture: HasSensorKey("soil_moisture")
                    ? new DiscoveredNumericFeature("soil_moisture", "Soil Moisture", IsControllable: false, Unit: "%")
                    : null,
                Noise: HasSensorKey("loudness")
                    ? new DiscoveredNumericFeature("loudness", "Noise Level", IsControllable: false, Unit: "dB")
                    : null,
                UvIndex: HasSensorKey("ultraviolet")
                    ? new DiscoveredNumericFeature("ultraviolet", "UV Index", IsControllable: false, Unit: "UV Index")
                    : null,
                Power: hasPower
                    ? new DiscoveredNumericFeature("power", "Power", IsControllable: false, Unit: "W")
                    : null,
                Energy: hasEnergy
                    ? new DiscoveredNumericFeature("energy", "Energy", IsControllable: false, Unit: "kWh")
                    : null,
                Voltage: hasVoltage
                    ? new DiscoveredNumericFeature("voltage", "Voltage", IsControllable: false, Unit: "V")
                    : null,
                Current: hasCurrent
                    ? new DiscoveredNumericFeature("current", "Current", IsControllable: false, Unit: "A")
                    : null,
                OccupancyDetected: Toggle(ZWaveNotificationValues.Occupancy, null, "Occupancy Detected"),
                PresenceDetected: null,
                LeakDetected: Toggle(ZWaveNotificationValues.Leak, BinaryLeakKey, "Leak Detected"),
                VibrationDetected: Toggle(null, BinaryVibrationKey, "Vibration Detected"),
                TamperDetected: Toggle(ZWaveNotificationValues.Tamper, BinaryTamperKey, "Tamper Detected"),
                GasDetected: null,
                UnmappedProperties: ReadingsInOtherUnits(values));
        }

        if (ccIds.Contains(CommandClassIds.CentralScene))
        {
            var sceneNumbers = values
                .Where(v => v.CommandClass == CommandClassIds.CentralScene && v.PropertyKey is not null)
                .Select(v => v.PropertyKey!)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            return new DiscoveredSceneControllerDevice(sourceId, friendlyName, null, sceneNumbers);
        }

        return new DiscoveredUnknownDevice(sourceId, friendlyName, null);
    }

    private const int ZWaveBrightnessVendorMax = 99;

    private static DiscoveredEnumFeature? MapEnum(
        string stateKey, string displayName, IReadOnlyCollection<string> vendorValues, ValueMap<string> canonicalMap)
    {
        var canonicalTokens = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var vendorValue in vendorValues)
        {
            if (canonicalMap.TryMap(vendorValue, out var canonical) && seen.Add(canonical))
            {
                canonicalTokens.Add(canonical);
            }
        }

        return canonicalTokens.Count > 0
            ? new DiscoveredEnumFeature(stateKey, displayName, IsControllable: true, canonicalTokens)
            : null;
    }

    internal const string TypedSetpointKeyPrefix = "setpoint:";

    internal const string BatteryLevelKey = "battery";

    internal const string BatteryLowKey = "battery_low";

    internal const string CentralSceneProperty = "scene";

    private const string CelsiusUnit = "°C";

    private const string FahrenheitUnit = "°F";

    private static string TemperatureUnit(IEnumerable<ZwaveNodeValueDescriptor> values) =>
        values.Any(v => IsFahrenheit(v.Unit)) ? FahrenheitUnit : CelsiusUnit;

    internal static bool IsFahrenheit(string? unit) => string.Equals(unit?.Trim(), FahrenheitUnit, StringComparison.Ordinal);

    private static object? Celsius(ZwaveValueUpdateEnvelope e) =>
        IsFahrenheit(e.Unit) && TryCoerceDouble(e.Value, out var fahrenheit) ? UnitConverters.FahrenheitToCelsius(fahrenheit) : e.Value;

    private static string SetpointKeyFor(string setpointType) => TypedSetpointKeyPrefix + setpointType;

    private const string GenericSetpointKey = "setpoint";

    private const string HeatingSetpointType = "1";

    private const string CoolingSetpointType = "2";

    private static string? PickSetpointType(IReadOnlyList<ZwaveNodeValueDescriptor> setpoints, string typeNumber, string typeName) =>
        (setpoints.FirstOrDefault(v => v.PropertyKey == typeNumber)
         ?? setpoints.FirstOrDefault(v => string.Equals(v.PropertyKeyName, typeName, StringComparison.OrdinalIgnoreCase)))
        ?.PropertyKey;

    public static ZwaveCommandEnvelope? TryBuildCommand(
        string adapterInstanceId, int nodeId, string featureKey, object? value)
    {
        if (featureKey.StartsWith(TypedSetpointKeyPrefix, StringComparison.Ordinal))
        {
            var setpointType = featureKey[TypedSetpointKeyPrefix.Length..];
            return new ZwaveCommandEnvelope(
                adapterInstanceId, Guid.NewGuid(), nodeId, "Thermostat Setpoint",
                CommandClassIds.ThermostatSetpoint, null, "setpoint", setpointType, value);
        }

        return featureKey switch
        {
            var key when key.StartsWith("state_ep", StringComparison.Ordinal) &&
                         int.TryParse(key.AsSpan("state_ep".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var endpoint) && endpoint > 0 =>
                new ZwaveCommandEnvelope(adapterInstanceId, Guid.NewGuid(), nodeId, "Switch Binary",
                    CommandClassIds.SwitchBinary, endpoint, "targetValue", null, value),
            "state" or "switch" => new ZwaveCommandEnvelope(
                adapterInstanceId, Guid.NewGuid(), nodeId, "Switch Binary",
                CommandClassIds.SwitchBinary, null, "targetValue", null, value),
            "lock_state" => new ZwaveCommandEnvelope(
                adapterInstanceId, Guid.NewGuid(), nodeId, "Door Lock",
                CommandClassIds.DoorLock, null, "targetMode", null, value),
            "system_mode" => new ZwaveCommandEnvelope(
                adapterInstanceId, Guid.NewGuid(), nodeId, "Thermostat Mode",
                CommandClassIds.ThermostatMode, null, "mode", null, value),
            _ => null
        };
    }

    private static MappedFeature MapSwitchBinary(ZwaveValueUpdateEnvelope e) =>
        new("state", e.Value, null, "switch");

    private static MappedFeature MapSwitchMultilevel(ZwaveValueUpdateEnvelope e) =>
        new("brightness", e.Value, "%", "light");

    private static MappedFeature MapColorSwitch(ZwaveValueUpdateEnvelope e) =>
        new($"color_{(e.PropertyKeyName ?? e.PropertyKey ?? e.Property).ToLowerInvariant()}", e.Value, null, "light");

    private static MappedFeature MapThermostatSetpoint(ZwaveValueUpdateEnvelope e) =>
        new(e.PropertyKey is null ? GenericSetpointKey : SetpointKeyFor(e.PropertyKey), Celsius(e), "°C", "climate");

    private static MappedFeature MapThermostatMode(ZwaveValueUpdateEnvelope e) =>
        new("system_mode", e.Value, null, "climate");

    private static MappedFeature? MapSensorMultilevel(ZwaveValueUpdateEnvelope e)
    {
        var zwaveName = e.PropertyKey ?? e.Property;
        var canonicalKey = CanonicalSensorKeyFor(zwaveName);
        return canonicalKey switch
        {
            "temperature" => new MappedFeature("temperature", Celsius(e), "°C", "sensor"),
            "humidity" => new MappedFeature("humidity", e.Value, "%", "sensor"),
            "illuminance" => new MappedFeature("illuminance", e.Value, "lx", "sensor"),
            "co2" => new MappedFeature("co2", e.Value, "ppm", "sensor"),
            "voc" => new MappedFeature("voc", e.Value, "µg/m³", "sensor"),
            "pm1" => new MappedFeature("pm1", e.Value, "µg/m³", "sensor"),
            "pm25" => new MappedFeature("pm25", e.Value, "µg/m³", "sensor"),
            "pm10" => new MappedFeature("pm10", e.Value, "µg/m³", "sensor"),
            "formaldehyde" => new MappedFeature("formaldehyde", FormaldehydeMicrogramsPerCubicMeter(e.Value), "µg/m³", "sensor"),
            "soil_moisture" => new MappedFeature("soil_moisture", e.Value, "%", "sensor"),
            "loudness" => new MappedFeature("loudness", e.Value, "dB", "sensor"),
            "ultraviolet" => new MappedFeature("ultraviolet", e.Value, "UV Index", "sensor"),
            "power" => new MappedFeature("power", e.Value, "W", "sensor"),
            "voltage" => new MappedFeature("voltage", e.Value, "V", "sensor"),
            "current" => new MappedFeature("current", e.Value, "A", "sensor"),
            _ => new MappedFeature($"sensor_{zwaveName.ToLowerInvariant().Replace(' ', '_')}", e.Value, e.Unit, "sensor")
        };
    }

    private static MappedFeature? MapMeter(ZwaveValueUpdateEnvelope e)
    {
        var scaleName = e.PropertyKeyName ?? e.PropertyKey ?? e.Property;
        var canonicalKey = CanonicalMeterKeyFor(scaleName);
        return canonicalKey switch
        {
            "energy" or "energy" + ProducedSuffix => new MappedFeature(canonicalKey, e.Value, "kWh", "sensor"),
            "power" or "power" + ProducedSuffix => new MappedFeature(canonicalKey, e.Value, "W", "sensor"),
            "voltage" or "voltage" + ProducedSuffix => new MappedFeature(canonicalKey, e.Value, "V", "sensor"),
            "current" or "current" + ProducedSuffix => new MappedFeature(canonicalKey, e.Value, "A", "sensor"),
            _ => new MappedFeature(
                $"meter_{(scaleName ?? "unknown").ToLowerInvariant().Replace(' ', '_')}", e.Value, e.Unit, "sensor")
        };
    }

    private static MappedFeature MapNotification(ZwaveValueUpdateEnvelope e)
    {
        var key = ZWaveNotificationValues.KeyFor(e.Property, e.PropertyKey);
        return key is null
            ? new MappedFeature(ZWaveNotificationValues.RawKeyFor(e.Property, e.PropertyKey), e.Value, null, "sensor")
            : new MappedFeature(key, ZWaveNotificationValues.ReadState(key, TryCoerceInt(e.Value, out var code) ? code : null), null, "sensor");
    }

    private const string BinaryMotionKey = "binary_motion";
    private const string BinaryContactKey = "binary_contact";
    private const string BinaryLeakKey = "binary_leak";
    private const string BinaryTamperKey = "binary_tamper";
    private const string BinaryVibrationKey = "binary_vibration";
    private const string BinarySmokeKey = "binary_smoke";
    private const string BinaryCarbonMonoxideKey = "binary_carbon_monoxide";

    private static string? BinarySensorKeyFor(string sensorType) => sensorType switch
    {
        "Motion" or "Any" or "General Purpose" or "Aux" => BinaryMotionKey,
        "Door/Window" => BinaryContactKey,
        "Water" => BinaryLeakKey,
        "Tamper" => BinaryTamperKey,
        "Glass Break" => BinaryVibrationKey,
        "Smoke" => BinarySmokeKey,
        "CO" => BinaryCarbonMonoxideKey,
        _ => null,
    };

    private static bool HasBinarySensor(IReadOnlyList<ZwaveNodeValueDescriptor> values, string key) =>
        values.Any(v => v.CommandClass == CommandClassIds.BinarySensor && BinarySensorKeyFor(v.Property) == key);

    private static MappedFeature MapBinarySensor(ZwaveValueUpdateEnvelope e) =>
        new(BinarySensorKeyFor(e.Property) ?? "binary_sensor_" + e.Property.ToLowerInvariant().Replace(' ', '_'), e.Value, null, "sensor");

    private const double FormaldehydeMicrogramsPerMole = 30_026_000;

    private static object? FormaldehydeMicrogramsPerCubicMeter(object? molesPerCubicMeter) =>
        TryCoerceDouble(molesPerCubicMeter, out var moles) ? moles * FormaldehydeMicrogramsPerMole : molesPerCubicMeter;

    private static bool TryCoerceDouble(object? value, out double result)
    {
        switch (value)
        {
            case System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Number } element:
                result = element.GetDouble();
                return true;
            case int or long or double:
                result = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static bool HasCanonicalUnit(string canonicalKey, string? unit) => unit is null || canonicalKey switch
    {
        "humidity" => unit == "%",
        "illuminance" => unit is "Lux" or "lx",
        "power" => unit == "W",
        "voltage" => unit == "V",
        "current" => unit == "A",
        "voc" or "pm1" or "pm25" or "pm10" => unit == "µg/m³",
        _ => true,
    };

    private static List<DiscoveredUnmappedProperty>? ReadingsInOtherUnits(IReadOnlyList<ZwaveNodeValueDescriptor> values)
    {
        var readings = values
            .Where(v => v.CommandClass == CommandClassIds.SensorMultilevel)
            .Select(v => (Key: CanonicalSensorKeyFor(v.PropertyKey ?? v.Property), Value: v))
            .Where(reading => reading.Key is not null && !HasCanonicalUnit(reading.Key, reading.Value.Unit))
            .DistinctBy(reading => reading.Key)
            .Select(reading => new DiscoveredUnmappedProperty(
                reading.Key!, reading.Value.Label ?? reading.Value.Property, IsControllable: false, ValueType: "number", Unit: reading.Value.Unit))
            .ToList();
        return readings.Count > 0 ? readings : null;
    }

    private static MappedFeature MapBattery(ZwaveValueUpdateEnvelope e)
    {
        var key = (e.Property ?? string.Empty).ToLowerInvariant();
        return key switch
        {
            "islow" => new MappedFeature(BatteryLowKey, e.Value, null, "sensor"),
            _ => new MappedFeature(BatteryLevelKey, e.Value, "%", "sensor")
        };
    }

    private static MappedFeature MapDoorLock(ZwaveValueUpdateEnvelope e) =>
        new("lock_state", e.Value, null, "lock");
}
