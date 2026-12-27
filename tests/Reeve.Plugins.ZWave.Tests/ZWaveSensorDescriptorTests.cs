using AwesomeAssertions;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.PluginAbstractions;
using Reeve.Plugins.ZWave;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class ZWaveSensorDescriptorTests
{
    private static ZwaveNodeValueDescriptor Sensor(string sensorTypeLabel, string? unit = null) =>
        new("Sensor Multilevel", 0x31, Endpoint: null,
            Property: "value",
            PropertyKey: sensorTypeLabel,
            Label: sensorTypeLabel,
            Unit: unit,
            Writable: false,
            CurrentValue: null);

    private static ZwaveNodeValueDescriptor Notification(string type, string variable) =>
        new("Notification", 0x71, Endpoint: 0,
            Property: type,
            PropertyKey: variable,
            Label: variable,
            Unit: null,
            Writable: false,
            CurrentValue: null);

    private static ZwaveNodeValueDescriptor BinarySensor(string sensorType) =>
        new("Binary Sensor", 0x30, Endpoint: 0, Property: sensorType, PropertyKey: null, Label: null, Unit: null, Writable: false, CurrentValue: null);

    private static DiscoveredSensorDevice Classify(params ZwaveNodeValueDescriptor[] values)
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("inst:42", "Test Sensor", values);
        discovered.Should().BeOfType<DiscoveredSensorDevice>("a node with sensor/notification CCs classifies as a sensor");
        return (DiscoveredSensorDevice)discovered;
    }

    [Fact]
    public void Co2_SuffixedLabel_MapsToCorrectSlot()
    {
        var sensor = Classify(Sensor("Carbon dioxide (CO₂) level", "ppm"));

        sensor.Co2.Should().NotBeNull("a 'Carbon dioxide (CO₂) level' sensor must fill the Co2 slot");
        sensor.Co2!.StateKey.Should().Be("co2", "Co2 slot StateKey must be 'co2'");
        sensor.Co2.IsControllable.Should().BeFalse("CO₂ sensor is read-only");

        sensor.Temperature.Should().BeNull("CO₂ must not bleed into Temperature");
        sensor.Voc.Should().BeNull("CO₂ must not bleed into VOC");
    }

    [Fact]
    public void Power_ExactCleanWord_MapsToCorrectSlot()
    {
        var sensor = Classify(Sensor("Power", "W"));

        sensor.Power.Should().NotBeNull("'Power' (exact clean-word) must fill the Power slot");
        sensor.Power!.StateKey.Should().Be("power");
        sensor.Power.IsControllable.Should().BeFalse("Power sensor is read-only");

        sensor.Energy.Should().BeNull("Energy is not produced — must stay null for a Power sensor");
    }

    [Fact]
    public void Pm25_SubstringMatch_MapsToCorrectSlot()
    {
        var sensor = Classify(Sensor("Particulate Matter 2.5", "µg/m³"));

        sensor.Pm25.Should().NotBeNull("'Particulate Matter 2.5' must fill the Pm25 slot");
        sensor.Pm25!.StateKey.Should().Be("pm25");
        sensor.Pm25.IsControllable.Should().BeFalse("PM2.5 sensor is read-only");

        sensor.Pm1.Should().BeNull("PM2.5 must NOT bleed into Pm1");
        sensor.Pm10.Should().BeNull("PM2.5 must NOT bleed into Pm10");
    }

    [Fact]
    public void Energy_IsNull_NeverEmittedByMultilevelSensor()
    {
        var sensor = Classify(Sensor("Power", "W"));

        sensor.Energy.Should().BeNull("Energy (kWh) is not produced — it comes from Meter CC (0x32), not Multilevel Sensor");
    }

    [Fact]
    public void Power_Voltage_Current_AllMappedReadOnly()
    {
        var sensor = Classify(
            Sensor("Power", "W"),
            Sensor("Voltage", "V"),
            Sensor("Current", "A"));

        sensor.Power.Should().NotBeNull("'Power' maps to the Power slot");
        sensor.Power!.StateKey.Should().Be("power");
        sensor.Power.IsControllable.Should().BeFalse("Power is read-only");

        sensor.Voltage.Should().NotBeNull("'Voltage' maps to the Voltage slot");
        sensor.Voltage!.StateKey.Should().Be("voltage");
        sensor.Voltage.IsControllable.Should().BeFalse("Voltage is read-only");

        sensor.Current.Should().NotBeNull("'Current' maps to the Current slot");
        sensor.Current!.StateKey.Should().Be("current");
        sensor.Current.IsControllable.Should().BeFalse("Current is read-only");

        sensor.Energy.Should().BeNull("Energy is not produced");
    }

    [Fact]
    public void WaterAlarm_MapsToLeakDetected()
    {
        var sensor = Classify(Notification("Water Alarm", "Sensor status"));

        sensor.LeakDetected.Should().NotBeNull(
            "'water alarm' notification must fill the LeakDetected slot");
        sensor.LeakDetected!.StateKey.Should().Be("leak",
            "LeakDetected slot uses StateKey 'leak'");
        sensor.LeakDetected.IsControllable.Should().BeFalse("LeakDetected is read-only");

        sensor.MotionDetected.Should().BeNull("water alarm must NOT map to MotionDetected");
    }

    [Fact]
    public void Occupancy_MapsToOccupancyDetected_NotMotionDetected()
    {
        var sensor = Classify(Notification("Home monitoring", "Home occupancy status"));

        sensor.OccupancyDetected.Should().NotBeNull(
            "a label containing 'occupancy' must fill the OccupancyDetected slot");
        sensor.OccupancyDetected!.StateKey.Should().Be("occupancy");
        sensor.OccupancyDetected.IsControllable.Should().BeFalse("OccupancyDetected is read-only");

        sensor.MotionDetected.Should().BeNull(
            "occupancy must NOT map to MotionDetected (separate slots)");
    }

    [Fact]
    public void MotionDetection_MapsToMotionDetected_NotOccupancy()
    {
        var sensor = Classify(Notification("Home Security", "Motion sensor status"));

        sensor.MotionDetected.Should().NotBeNull(
            "'motion detection' must fill the MotionDetected slot");
        sensor.MotionDetected!.StateKey.Should().Be("motion");
        sensor.MotionDetected.IsControllable.Should().BeFalse("MotionDetected is read-only");

        sensor.OccupancyDetected.Should().BeNull(
            "'motion detection' must NOT map to OccupancyDetected (separate slots)");
    }

    [Fact]
    public void Tamper_MapsToTamperDetected()
    {
        var sensor = Classify(Notification("Home Security", "Cover status"));

        sensor.TamperDetected.Should().NotBeNull(
            "a label containing 'tamper' must fill the TamperDetected slot");
        sensor.TamperDetected!.StateKey.Should().Be("tamper");
        sensor.TamperDetected.IsControllable.Should().BeFalse("TamperDetected is read-only");
    }

    [Fact]
    public void Pm10_Label_MapsToPm10_NotPm1()
    {
        var sensor = Classify(Sensor("Particulate Matter 10", "µg/m³"));

        sensor.Pm10.Should().NotBeNull("'Particulate Matter 10' must fill the Pm10 slot");
        sensor.Pm10!.StateKey.Should().Be("pm10");
        sensor.Pm10.IsControllable.Should().BeFalse("PM10 is read-only");

        sensor.Pm1.Should().BeNull(
            "'Particulate Matter 10' must NOT fill Pm1 because ordered substring matching must not match PM1 inside PM10");
        sensor.Pm25.Should().BeNull("'Particulate Matter 10' must NOT fill Pm25");
    }

    [Fact]
    public void Pm25_Label_MapsToPm25_NotPm1_NotPm10()
    {
        var sensor = Classify(Sensor("Particulate Matter 2.5", "µg/m³"));

        sensor.Pm25.Should().NotBeNull("'Particulate Matter 2.5' must fill the Pm25 slot");
        sensor.Pm25!.StateKey.Should().Be("pm25");

        sensor.Pm1.Should().BeNull("'Particulate Matter 2.5' must NOT fill Pm1");
        sensor.Pm10.Should().BeNull("'Particulate Matter 2.5' must NOT fill Pm10");
    }

    [Fact]
    public void Pm1_PlainLabel_MapsToPm1_Fallback()
    {
        var sensor = Classify(Sensor("Particulate Matter 1", "µg/m³"));

        sensor.Pm1.Should().NotBeNull("'Particulate Matter 1' must fill the Pm1 slot (fallback)");
        sensor.Pm1!.StateKey.Should().Be("pm1");

        sensor.Pm10.Should().BeNull("'Particulate Matter 1' must NOT fill Pm10");
        sensor.Pm25.Should().BeNull("'Particulate Matter 1' must NOT fill Pm25");
    }

    [Fact]
    public void AllThreePmSizes_AllMapped_Independently()
    {
        var sensor = Classify(
            Sensor("Particulate Matter 2.5", "µg/m³"),
            Sensor("Particulate Matter 10", "µg/m³"),
            Sensor("Particulate Matter 1", "µg/m³"));

        sensor.Pm1.Should().NotBeNull("PM1 slot must be filled");
        sensor.Pm25.Should().NotBeNull("PM2.5 slot must be filled");
        sensor.Pm10.Should().NotBeNull("PM10 slot must be filled");

        sensor.Pm1!.StateKey.Should().Be("pm1");
        sensor.Pm25!.StateKey.Should().Be("pm25");
        sensor.Pm10!.StateKey.Should().Be("pm10");
    }

    [Fact]
    public void SoilMoisture_Label_MapsToSoilMoisture()
    {
        var sensor = Classify(Sensor("Soil humidity", "%"));

        sensor.SoilMoisture.Should().NotBeNull("'Soil humidity' must fill the SoilMoisture slot");
        sensor.SoilMoisture!.StateKey.Should().Be("soil_moisture");
        sensor.SoilMoisture.IsControllable.Should().BeFalse("SoilMoisture is read-only");
    }

    [Fact]
    public void SoilMoisture_AlternativeLabel_MapsToSoilMoisture()
    {
        var sensor = Classify(Sensor("Soil moisture", "%"));

        sensor.SoilMoisture.Should().NotBeNull("'Soil moisture' must fill the SoilMoisture slot");
        sensor.SoilMoisture!.StateKey.Should().Be("soil_moisture");
    }

    [Fact]
    public void SoilTemperature_MustNOT_MapToSoilMoisture()
    {
        var sensor = Classify(Sensor("Soil temperature", "°C"));

        sensor.SoilMoisture.Should().BeNull(
            "'Soil temperature' must NOT fill SoilMoisture because only soil moisture fills it");
    }

    [Fact]
    public void EnvironmentalCapabilities_AreReadOnly()
    {
        var sensor = Classify(
            Sensor("Carbon dioxide (CO₂) level", "ppm"),
            Sensor("Volatile Organic Compound level", "µg/m³"),
            Sensor("Particulate Matter 2.5", "µg/m³"),
            Sensor("Particulate Matter 10", "µg/m³"),
            Sensor("Particulate Matter 1", "µg/m³"),
            Sensor("Formaldehyde level", "µg/m³"),
            Sensor("ultraviolet", "UV Index"),
            Sensor("loudness", "dB"),
            Sensor("Soil humidity", "%"),
            Notification("Home monitoring", "Home occupancy status"),
            Notification("Water Alarm", "Sensor status"),
            Notification("Home Security", "Cover status"),
            BinarySensor("Glass Break"));

        sensor.Co2.Should().NotBeNull();
        sensor.Co2!.IsControllable.Should().BeFalse("Co2 is read-only");

        sensor.Voc.Should().NotBeNull();
        sensor.Voc!.IsControllable.Should().BeFalse("Voc is read-only");

        sensor.Pm25.Should().NotBeNull();
        sensor.Pm25!.IsControllable.Should().BeFalse("Pm25 is read-only");

        sensor.Pm10.Should().NotBeNull();
        sensor.Pm10!.IsControllable.Should().BeFalse("Pm10 is read-only");

        sensor.Pm1.Should().NotBeNull();
        sensor.Pm1!.IsControllable.Should().BeFalse("Pm1 is read-only");

        sensor.Formaldehyde.Should().NotBeNull();
        sensor.Formaldehyde!.IsControllable.Should().BeFalse("Formaldehyde is read-only");

        sensor.UvIndex.Should().NotBeNull();
        sensor.UvIndex!.IsControllable.Should().BeFalse("UvIndex is read-only");

        sensor.Noise.Should().NotBeNull();
        sensor.Noise!.IsControllable.Should().BeFalse("Noise is read-only");

        sensor.SoilMoisture.Should().NotBeNull();
        sensor.SoilMoisture!.IsControllable.Should().BeFalse("SoilMoisture is read-only");

        sensor.OccupancyDetected.Should().NotBeNull();
        sensor.OccupancyDetected!.IsControllable.Should().BeFalse("OccupancyDetected is read-only");

        sensor.LeakDetected.Should().NotBeNull();
        sensor.LeakDetected!.IsControllable.Should().BeFalse("LeakDetected is read-only");

        sensor.TamperDetected.Should().NotBeNull();
        sensor.TamperDetected!.IsControllable.Should().BeFalse("TamperDetected is read-only");

        sensor.VibrationDetected.Should().NotBeNull();
        sensor.VibrationDetected!.IsControllable.Should().BeFalse("VibrationDetected is read-only");
    }

    [Fact]
    public void SmokeAlarm_RoutesToSmokeCoDetectorDevice_NotSensorDevice()
    {
        var notification = new ZwaveNodeValueDescriptor("Notification", 0x71, Endpoint: null,
            Property: "Smoke Alarm",
            PropertyKey: "Sensor status",
            Label: "Smoke alarm",
            Unit: null,
            Writable: false,
            CurrentValue: null);

        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("inst:42", "Smoke Detector", [notification]);

        discovered.Should().BeOfType<DiscoveredSmokeCoDetectorDevice>(
            "a 'smoke alarm' Notification node must route to DiscoveredSmokeCoDetectorDevice — " +
            "NOT DiscoveredSensorDevice (a smoke alarm is not a generic sensor)");
        discovered.Should().NotBeOfType<DiscoveredSensorDevice>(
            "smoke must NOT fall through to the generic sensor arm");
    }

    [Fact]
    public void GasAlarm_RoutesToGasDetectorDevice_NotSensorDevice()
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("inst:42", "Gas Detector",
            [Notification("Gas alarm", "Combustible gas status")]);

        discovered.Should().BeOfType<DiscoveredGasDetectorDevice>(
            "a 'gas alarm' Notification node must route to DiscoveredGasDetectorDevice");
        ((DiscoveredGasDetectorDevice)discovered).GasDetected.Should().NotBeNull(
            "the GasDetector exposes the gas detection slot");
        discovered.Should().NotBeOfType<DiscoveredSensorDevice>(
            "gas must NOT fall through to the generic sensor arm");
    }

    [Fact]
    public void GasArm_DoesNotSwallow_SmokeCoDetector()
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("inst:42", "Combined Alarm",
            [Notification("Smoke Alarm", "Sensor status"), Notification("Gas alarm", "Combustible gas status")]);

        discovered.Should().BeOfType<DiscoveredSmokeCoDetectorDevice>(
            "smoke/CO is classified before gas; a combined smoke+gas alarm is a SmokeCoDetector, not a GasDetector");
    }

    [Theory]
    [InlineData("Volatile Organic Compound level", "ppm", "voc")]
    [InlineData("Illuminance", "%", "illuminance")]
    [InlineData("Current", "mA", "current")]
    public void A_reading_in_a_unit_reeve_does_not_use_is_an_unmapped_property_with_its_own_unit(string sensorType, string unit, string key)
    {
        var sensor = Classify(Sensor(sensorType, unit));

        sensor.UnmappedProperties.Should().ContainSingle().Which.Should().Match<DiscoveredUnmappedProperty>(p => p.Key == key && p.Unit == unit);
        (sensor.Voc ?? sensor.Illuminance ?? sensor.Current).Should().BeNull();
    }

    [Fact]
    public void Each_binary_sensor_type_fills_its_own_slot()
    {
        var sensor = Classify(BinarySensor("Door/Window"), BinarySensor("Water"), BinarySensor("Tamper"));

        sensor.ContactOpen.Should().NotBeNull();
        sensor.LeakDetected.Should().NotBeNull();
        sensor.TamperDetected.Should().NotBeNull();
        sensor.MotionDetected.Should().BeNull();
    }
}
