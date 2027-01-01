using System.Globalization;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Daqifi.Sensors;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Sensors;

public class SensorSetupTests
{
    /// <summary>The numbers of the data sheets. The NTC values are of the Beta formula itself, worked out by hand.</summary>
    [Theory]
    [InlineData("4-20 mA transmitter", 1.0, 0)]
    [InlineData("4-20 mA transmitter", 3.0, 50)]
    [InlineData("LM35 temperature sensor", 0.25, 25)]
    [InlineData("TMP36 temperature sensor", 0.75, 25)]
    [InlineData("Current sensor (Hall)", 2.7, 2)]
    [InlineData("Current through a shunt", 0.05, 0.5)]
    [InlineData("Voltage divider", 2.4, 12)]
    [InlineData("NTC thermistor to GND", 1.65, 25)]
    [InlineData("NTC thermistor to the supply", 1.65, 25)]
    [InlineData("NTC thermistor to GND", 0.825, 51.959)]
    [InlineData("NTC thermistor to the supply", 2.475, 51.959)]
    public void The_defaults_of_a_sensor_give_the_value_of_its_data_sheet(string name, double volts, double expected)
    {
        var setup = Setup(name, out var channel);
        Assert.Null(setup.Problem);

        setup.ApplyCommand.Execute(null);
        channel.ActiveSample = new DataSample { Value = volts };

        Assert.True(channel.AppliesScaling);
        Assert.Equal(expected, channel.ActiveSample.Value, 3);
    }

    /// <summary>The help of these sensors says how a broken wire reads, and to set an alarm for it. The input then has no voltage, or the supply's.</summary>
    [Theory]
    [InlineData("4-20 mA transmitter", 0, -25)]
    [InlineData("NTC thermistor to the supply", 0, -273.15)]
    [InlineData("NTC thermistor to the supply", 0.002, -81.925)]
    [InlineData("NTC thermistor to GND", 3.3, -273.15)]
    [InlineData("NTC thermistor to GND", 3.298, -81.925)]
    public void A_broken_wire_gives_a_value_far_too_low(string name, double volts, double expected)
    {
        var setup = Setup(name, out var channel);

        setup.ApplyCommand.Execute(null);
        channel.ActiveSample = new DataSample { Value = volts };

        Assert.Equal(expected, channel.ActiveSample.Value, 3);
        Assert.Contains("broken wire", setup.Kind.Help);
    }

    /// <summary>With a scale that falls, no current is a value above the one at 4 mA, not below it.</summary>
    [Fact]
    public void A_broken_wire_of_a_falling_scale_gives_a_value_too_high()
    {
        var setup = Setup("4-20 mA transmitter", out var channel);
        setup.Fields.Single(field => field.Field.Key == "low").Text = "100";
        setup.Fields.Single(field => field.Field.Key == "high").Text = "0";

        setup.ApplyCommand.Execute(null);
        channel.ActiveSample = new DataSample { Value = 0 };

        Assert.Equal(125, channel.ActiveSample.Value, 3);
        Assert.Contains("beyond the one at 4 mA", setup.Kind.Help);
    }

    /// <summary>
    /// What a circuit gives on an input with 20 kΩ to GND, worked out from the circuit itself. Without the load, 25 °C
    /// was 34.4 °C or 16.1 °C, and 12 V was 9.23 V.
    /// </summary>
    [Theory]
    [InlineData("NTC thermistor to GND", 0, 0)]
    [InlineData("NTC thermistor to GND", 25, 25)]
    [InlineData("NTC thermistor to GND", 80, 80)]
    [InlineData("NTC thermistor to the supply", 0, 0)]
    [InlineData("NTC thermistor to the supply", 25, 25)]
    [InlineData("NTC thermistor to the supply", 80, 80)]
    [InlineData("Voltage divider", 12, 12)]
    [InlineData("4-20 mA transmitter", 0.004, 0)]
    [InlineData("4-20 mA transmitter", 0.020, 100)]
    public void The_load_of_a_Nyquist_1_input_is_counted_in(string name, double source, double expected)
    {
        static double Parallel(double r) => r * 20_000 / (r + 20_000);
        static double Ntc(double celsius) => 10_000 * Math.Exp(3950 * (1 / (celsius + 273.15) - 1 / 298.15));
        var volts = name switch
        {
            "NTC thermistor to GND" => 3.3 * Parallel(Ntc(source)) / (10_000 + Parallel(Ntc(source))),
            "NTC thermistor to the supply" => 3.3 * Parallel(10_000) / (Ntc(source) + Parallel(10_000)),
            "Voltage divider" => source * Parallel(7_500) / (30_000 + Parallel(7_500)),
            _ => source * Parallel(250),
        };
        var channel = new FakeChannel("AI0", "SN-1") { DeviceName = "Nq1" };
        var setup = new SensorSetupViewModel(channel) { Kind = SensorKind.All.Single(kind => kind.Name == name) };
        Assert.Equal("20000", setup.Fields.Single(field => field.Field.IsInputLoad).Text);

        setup.ApplyCommand.Execute(null);
        channel.ActiveSample = new DataSample { Value = volts };

        Assert.Equal(expected, channel.ActiveSample.Value, 3);
    }

    /// <summary>
    /// Measured on a Nyquist 1 on 2026-12-29: 5.02 V through a resistor of 9.85 kΩ, with nothing to GND but the input
    /// itself, gave 3.3302 V.
    /// </summary>
    [Fact]
    public void The_measured_voltage_of_a_real_board_gives_the_true_voltage()
    {
        var channel = new FakeChannel("AI0", "SN-1") { DeviceName = "Nq1" };
        var setup = new SensorSetupViewModel(channel) { Kind = SensorKind.All.Single(kind => kind.Name == "Voltage divider") };
        setup.Fields[0].Text = "9850";
        setup.Fields[1].Text = "1000000000000000";
        Assert.Equal("x * 1.4925", setup.Expression);

        setup.ApplyCommand.Execute(null);
        channel.ActiveSample = new DataSample { Value = 3.3302 };

        Assert.InRange(channel.ActiveSample.Value, 5.02 * 0.985, 5.02 * 1.015);
    }

    /// <summary>An amplifier between the sensor and the input takes the load away, and so does a very large number.</summary>
    [Fact]
    public void The_user_can_change_the_load()
    {
        var setup = new SensorSetupViewModel(new FakeChannel("AI0", "SN-1") { DeviceName = "Nq1" })
        {
            Kind = SensorKind.All.Single(kind => kind.Name == "Voltage divider"),
        };
        Assert.Equal("x * 6.5", setup.Expression);
        setup.Fields[2].Text = "30000";
        Assert.Equal("x * 6", setup.Expression);
        setup.Fields[2].Text = "1000000000000000";
        Assert.Equal("x * 5", setup.Expression);
    }

    [Theory]
    [InlineData("Nq1", "4-20 mA transmitter", true)]
    [InlineData("Nq1", "LM35 temperature sensor", false)]
    [InlineData("Nq1", "Current through a shunt", false)]
    [InlineData("Nq1", "Two known points", false)]
    [InlineData("Nq3", "4-20 mA transmitter", false)]
    [InlineData("", "4-20 mA transmitter", false)]
    public void Only_a_resistor_on_a_Nyquist_1_has_the_load(string device, string name, bool hasLoad)
    {
        var setup = new SensorSetupViewModel(new FakeChannel("AI0", "SN-1") { DeviceName = device })
        {
            Kind = SensorKind.All.Single(kind => kind.Name == name),
        };
        Assert.Equal(hasLoad, setup.Fields.Any(field => field.Field.IsInputLoad));
    }

    [Fact]
    public void Two_known_points_make_a_line_and_the_channel_shows_the_unit()
    {
        var setup = Setup("Two known points", out var channel);
        Assert.Null(setup.Problem);   // nothing typed, so nothing is wrong yet
        Assert.False(setup.ApplyCommand.CanExecute(null));
        setup.Fields[1].Text = "0";
        Assert.Equal("Fill in: First voltage.", setup.Problem);

        Fill(setup, "0.5", "0", "4.5", "10");
        setup.Unit = " bar ";
        Assert.Equal("x * 2.5 - 1.25", setup.Expression);
        setup.ApplyCommand.Execute(null);
        channel.ActiveSample = new DataSample { Value = 2.5 };

        Assert.Equal("5.000 bar", ChannelValueFormatter.Format(channel));
        // The raw voltage stays readable, so the setup can be done again.
        Assert.Equal(2.5, channel.UnscaledValue);
    }

    [Theory]
    [InlineData(new[] { "1", "0", "1", "10" }, "The two voltages must be different.")]
    [InlineData(new[] { "1", "5", "2", "5" }, "The two values must be different.")]
    [InlineData(new[] { "1", "abc", "2", "5" }, "Its value: this is not a number.")]
    public void Numbers_with_no_answer_say_why(string[] texts, string problem)
    {
        var setup = Setup("Two known points", out _);
        Fill(setup, texts);

        Assert.Equal(problem, setup.Problem);
        Assert.Empty(setup.Expression);
        Assert.False(setup.ApplyCommand.CanExecute(null));
    }

    /// <summary>A board with 12 bits for 5 V, as the Nyquist 1. The first line is what a real one measured.</summary>
    [Theory]
    [InlineData("0.0124", "0.0118", true)]
    [InlineData("0.0118", "0.0124", true)]
    [InlineData("1", "1.006", true)]
    [InlineData("1", "1.0062", false)]
    [InlineData("0", "0.01", false)]
    [InlineData("0.5", "4.5", false)]
    public void Two_voltages_that_are_almost_the_same_give_a_warning_and_can_be_used(string first, string second, bool warns)
    {
        var setup = new SensorSetupViewModel(new FakeChannel("AI0", "SN-1"), voltageStep: 5.0 / 4096);
        Fill(setup, first, "20", second, "80");

        Assert.Equal(warns, setup.Warning is not null);
        Assert.Null(setup.Problem);
        Assert.True(setup.ApplyCommand.CanExecute(null));
    }

    [Fact]
    public void The_warning_says_how_far_the_result_can_jump_and_goes_when_the_points_are_good()
    {
        var setup = new SensorSetupViewModel(new FakeChannel("AI0", "SN-1"), voltageStep: 5.0 / 4096);
        Fill(setup, "0.0124", "20", "0.0118", "80");
        setup.Unit = "°C";
        var mV = 1.2.ToString(CultureInfo.CurrentCulture);
        Assert.Contains($"moves by about {mV} mV. The result can jump by 120 °C.", setup.Warning, StringComparison.Ordinal);

        setup.Fields[2].Text = "1";
        Assert.Null(setup.Warning);
        setup.Fields[2].Text = "";
        Assert.Null(setup.Warning);
    }

    /// <summary>A fine converter on an input with much noise: the steps say nothing, the samples do.</summary>
    [Fact]
    public async Task The_noise_of_a_measured_voltage_counts_until_the_user_types_another_one()
    {
        var channel = new FakeChannel("AI0", "SN-1");
        var setup = new SensorSetupViewModel(channel, voltageStep: 0.00001);
        Fill(setup, "", "20", "1.03", "80");

        var measuring = setup.Fields[0].MeasureCommand.ExecuteAsync(null);
        foreach (var volts in new[] { 0.98, 1.02, 0.98, 1.02 }) { channel.ActiveSample = new DataSample { Value = volts }; }
        await measuring;
        Assert.Contains("moves by about 80 mV", setup.Warning, StringComparison.Ordinal);

        setup.Fields[0].Text = "1.001";
        Assert.Null(setup.Warning);
    }

    /// <summary>The boxes of one sensor must not be read as those of the next one.</summary>
    [Fact]
    public void Another_sensor_after_a_finished_one_starts_with_its_own_numbers()
    {
        var setup = Setup("Two known points", out _);
        Fill(setup, "0.5", "20", "4.5", "80");
        setup.Unit = "bar";

        foreach (var kind in SensorKind.All.Skip(1).Concat(SensorKind.All.Reverse().Skip(1)))
        {
            setup.Kind = kind;
            Assert.Equal(kind.Unit, setup.Unit);
            Assert.Equal(kind.Fields.Where(field => !field.IsInputLoad), setup.Fields.Select(field => field.Field));
            Assert.Null(setup.Warning);
        }

        setup.Kind = SensorKind.All.Single(kind => kind.Name == "4-20 mA transmitter");
        Assert.Equal("x * 25 - 25", setup.Expression);
        Assert.Null(setup.Problem);
    }

    [Fact]
    public void A_resistor_of_zero_is_refused()
    {
        var setup = Setup("Current through a shunt", out _);
        setup.Fields[0].Text = "0";
        Assert.Equal("Shunt resistor: must be more than 0.", setup.Problem);
    }

    [Fact]
    public async Task Measure_puts_the_raw_voltage_in_the_box_also_when_the_channel_is_scaled()
    {
        var setup = Setup("Two known points", out var channel);
        channel.ScaleExpression = "x * 100";
        channel.IsScalingActive = true;
        channel.ActiveSample = new DataSample { Value = 9 };

        var measuring = setup.Fields[0].MeasureCommand.ExecuteAsync(null);
        channel.ActiveSample = new DataSample { Value = 1 };
        channel.ActiveSample = new DataSample { Value = 1.5 };
        await measuring;

        // The mean of the samples that came after the click, without the one before it.
        Assert.Equal(1.25.ToString(CultureInfo.CurrentCulture), setup.Fields[0].Text);
    }

    [Fact]
    public async Task Measure_waits_for_the_next_sample_of_a_slow_stream()
    {
        var setup = Setup("Two known points", out var channel);
        channel.ActiveSample = new DataSample { Value = 9 };

        var measuring = setup.Fields[0].MeasureCommand.ExecuteAsync(null);
        await Task.Delay(SensorSetupViewModel.MeasureTime * 1.5);
        Assert.False(measuring.IsCompleted);
        channel.ActiveSample = new DataSample { Value = 2 };
        await measuring;

        Assert.Equal("2", setup.Fields[0].Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Measure_never_takes_an_old_voltage(bool isStopped)
    {
        var setup = Setup("Two known points", out var channel);
        channel.ActiveSample = new DataSample { Value = 1.25 };
        if (isStopped) { channel.ActiveSample = null; }
        setup.RefreshNow();
        Assert.Equal(isStopped, setup.Now == "Start the channel to see its value here.");

        await setup.Fields[0].MeasureCommand.ExecuteAsync(null);

        Assert.Empty(setup.Fields[0].Text);
        Assert.StartsWith("No reading came from this input.", setup.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_recording_that_holds_the_scaling_blocks_the_setup()
    {
        var setup = Setup("LM35 temperature sensor", out var channel);
        channel.HoldScaling();
        setup.RefreshNow();
        Assert.False(setup.ApplyCommand.CanExecute(null));
    }

    /// <summary>A recording keeps the unit that it started with, as it keeps the expression.</summary>
    [Fact]
    public void A_recording_keeps_its_unit()
    {
        Setup("LM35 temperature sensor", out var channel).ApplyCommand.Execute(null);
        channel.HoldScaling();
        channel.ScaledUnit = "K";
        channel.ActiveSample = new DataSample { Value = 0.25 };
        Assert.Equal("25.000 °C", ChannelValueFormatter.Format(channel));
    }

    [Theory]
    [InlineData("0.1", "0.1")]
    [InlineData("1234567890", "1234567890")]
    [InlineData("0.00001234", "0.00001234")]
    [InlineData("-3.3333333333333", "-3.33333333")]
    public void Numbers_have_no_exponent(string value, string text) =>
        Assert.Equal(text, SensorKind.Number(double.Parse(value, CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData("  m³/h ", "m³/h")]
    [InlineData("bar (g)", "bar g")]
    [InlineData("0/1", null)]
    [InlineData("()", null)]
    [InlineData("a very long unit", "a very long")]
    public void A_unit_has_only_what_a_CSV_header_can_hold(string text, string? unit) =>
        Assert.Equal(unit, AbstractChannel.CleanUnit(text));

    [Fact]
    public void The_unit_of_a_recording_is_in_the_CSV_header()
    {
        const string serial = "9090539562006014104";
        var metadata = new SessionDeviceMetadata
        {
            DeviceSerialNo = serial,
            Channels = SessionDeviceMetadata.SerializeChannels([new RecordedChannel("Oven", "AI3", true, "°C")]),
        };
        var headers = CsvColumnHeaders.Channels([new("Nq1", serial, "Oven", ChannelType.Analog)], [metadata], analogUnit: null);
        Assert.Equal(["Oven [AI3] (°C)"], headers);
    }

    /// <summary>The version before this one reads the list, so it is the same text when there is no unit.</summary>
    [Fact]
    public void A_channel_list_without_units_is_stored_as_before()
    {
        var text = SessionDeviceMetadata.SerializeChannels([new RecordedChannel("AI0", "AI0", false)]);
        Assert.DoesNotContain("Unit", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_settings_of_a_channel_keep_the_unit()
    {
        var settings = new ChannelUserSettings("Oven", "x * 100", true, null, "°C");
        var element = new System.Xml.Linq.XElement("Channel", settings.ToXmlAttributes());
        Assert.Equal(settings, ChannelUserSettings.FromXml("Oven", element));
    }

    private static SensorSetupViewModel Setup(string name, out FakeChannel channel)
    {
        channel = new FakeChannel("AI0", "SN-1");
        return new SensorSetupViewModel(channel) { Kind = SensorKind.All.Single(kind => kind.Name == name) };
    }

    private static void Fill(SensorSetupViewModel setup, params string[] texts)
    {
        for (var i = 0; i < texts.Length; i++) { setup.Fields[i].Text = texts[i]; }
    }
}
