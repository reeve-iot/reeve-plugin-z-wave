namespace Reeve.Plugins.ZWave;

internal static class ZWaveNotificationValues
{
    internal const string Smoke = "smoke";
    internal const string CarbonMonoxide = "carbon_monoxide";
    internal const string Gas = "gas";
    internal const string ToxicGas = "gas_toxic";
    internal const string Contact = "contact";
    internal const string Motion = "motion";
    internal const string Tamper = "tamper";
    internal const string Leak = "leak";
    internal const string Occupancy = "occupancy";

    internal const string SmokePrefix = "smoke";
    internal const string CarbonMonoxidePrefix = "co";
    internal const string GasPrefix = "gas";

    internal const string AlarmStatusSuffix = "_alarm_status";
    internal const string TestFailedSuffix = "_test_failed";
    internal const string EndOfLifeSuffix = "_end_of_life";
    internal const string InspectionSuffix = "_inspection_due";
    internal const string DustSuffix = "_dust";

    private const int WindowOrDoorOpen = 22;
    private const int OpenInRegularPosition = 0x1600;
    private const int OpenInTiltPosition = 0x1601;
    private const int WindowOrDoorClosed = 23;
    private const int TestPassed = 1;
    private const int TestFailed = 2;

    private static readonly IReadOnlyDictionary<string, string> KeysByNotificationValue =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Id("Smoke Alarm", "Sensor status")] = Smoke,
            [Id("Smoke Alarm", "Alarm status")] = SmokePrefix + AlarmStatusSuffix,
            [Id("Smoke Alarm", "Maintenance status")] = SmokePrefix + EndOfLifeSuffix,
            [Id("Smoke Alarm", "Periodic inspection status")] = SmokePrefix + InspectionSuffix,
            [Id("Smoke Alarm", "Dust in device status")] = SmokePrefix + DustSuffix,
            [Id("CO Alarm", "Sensor status")] = CarbonMonoxide,
            [Id("CO Alarm", "Test status")] = CarbonMonoxidePrefix + TestFailedSuffix,
            [Id("CO Alarm", "Alarm status")] = CarbonMonoxidePrefix + AlarmStatusSuffix,
            [Id("CO Alarm", "Maintenance status")] = CarbonMonoxidePrefix + EndOfLifeSuffix,
            [Id("CO Alarm", "Periodic inspection status")] = CarbonMonoxidePrefix + InspectionSuffix,
            [Id("Gas alarm", "Combustible gas status")] = Gas,
            [Id("Gas alarm", "Toxic gas status")] = ToxicGas,
            [Id("Gas alarm", "Alarm status")] = GasPrefix + AlarmStatusSuffix,
            [Id("Gas alarm", "Maintenance status")] = GasPrefix + EndOfLifeSuffix,
            [Id("Access Control", "Door state")] = Contact,
            [Id("Home Security", "Motion sensor status")] = Motion,
            [Id("Home Security", "Cover status")] = Tamper,
            [Id("Water Alarm", "Sensor status")] = Leak,
            [Id("Home monitoring", "Home occupancy status")] = Occupancy,
        };

    internal static string? KeyFor(string notificationType, string? variable) =>
        KeysByNotificationValue.GetValueOrDefault(Id(notificationType, variable));

    internal static string RawKeyFor(string notificationType, string? variable) =>
        "notification_" + Id(notificationType, variable).ToLowerInvariant().Replace(' ', '_').Replace('/', '_');

    internal static bool IsSmokeAlarm(string notificationType) => IsType(notificationType, "Smoke Alarm");

    internal static bool IsCarbonMonoxideAlarm(string notificationType) => IsType(notificationType, "CO Alarm");

    internal static bool IsGasAlarm(string notificationType) => IsType(notificationType, "Gas alarm");

    internal static object? ReadState(string key, int? code) => key switch
    {
        _ when code is null => null,
        _ when key.EndsWith(AlarmStatusSuffix, StringComparison.Ordinal) => code,
        _ when key.EndsWith(TestFailedSuffix, StringComparison.Ordinal) => code switch
        {
            TestPassed => false,
            TestFailed => true,
            _ => null,
        },
        Contact => code switch
        {
            WindowOrDoorOpen or OpenInRegularPosition or OpenInTiltPosition => true,
            WindowOrDoorClosed => false,
            _ => null,
        },
        _ => code != 0,
    };

    private static bool IsType(string notificationType, string expected) =>
        string.Equals(notificationType, expected, StringComparison.OrdinalIgnoreCase);

    private static string Id(string notificationType, string? variable) =>
        variable is null ? notificationType : $"{notificationType} {variable}";
}
