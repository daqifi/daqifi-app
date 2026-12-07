using System.Globalization;
using System.Xml.Linq;
using Daqifi.Desktop.Converters;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using OxyPlot;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Pins issue #493: the app shows the serial of a live device or a profile in the hex form
/// <c>*IDN?</c> reports, while every stored serial — the session key, the profile identity — stays
/// the string Core produces. Logged Data uses the same hex form since issue #836; see
/// <c>LoggedDataSerialTextTests</c>.
///
/// <para>
/// The reference values are read off real hardware, not derived from the code under test. The bench
/// Nq1 answers <c>*IDN?</c> with <c>DAQiFi,Nq1,7E2815916200E898,01-02</c> over USB, and the app
/// stores its serial as <c>9090539562006014104</c> (the protobuf <c>DeviceSn</c>, rendered base-10).
/// The firmware builds that third field with <c>"%016llX"</c>, so the display form is 16 upper-case
/// hex digits, zero-padded, with no prefix.
/// </para>
/// </summary>
public class SerialDisplayTests
{
    private const string BenchDecimal = "9090539562006014104";
    private const string BenchIdnHex = "7E2815916200E898";

    #region DecimalToHex and HexToDecimal (issue #553)

    [Theory]
    [InlineData(BenchDecimal, BenchIdnHex)]
    [InlineData("1024", "0000000000000400")]
    [InlineData("0", "0000000000000000")]
    public void A_stored_decimal_serial_has_the_hex_form_the_screen_shows(string stored, string expected) =>
        Assert.Equal(expected, DeviceSerials.DecimalToHex(stored));

    /// <summary>
    /// Only the spelling Core writes has a hex form. A padded or signed text, a text with spaces, a
    /// hex text, a USB descriptor string and a missing serial have none, so a save never writes a
    /// hex serial for a different board.
    /// </summary>
    [Theory]
    [InlineData("0000000000000400")]
    [InlineData("0400")]
    [InlineData("+400")]
    [InlineData(" 400")]
    [InlineData(BenchIdnHex)]
    [InlineData("PROFILE-TWO-1")]
    [InlineData("")]
    [InlineData(null)]
    public void A_serial_that_Core_did_not_write_as_decimal_has_no_hex_form(string? stored) =>
        Assert.Null(DeviceSerials.DecimalToHex(stored));

    [Theory]
    [InlineData("0000000000000400", "1024")] // all digits, still hex: not board 400
    [InlineData(BenchIdnHex, BenchDecimal)]
    [InlineData("7e2815916200e898", BenchDecimal)]
    [InlineData("400", "1024")]
    [InlineData(" 0000000000000400 ", "1024")]
    [InlineData("FFFFFFFFFFFFFFFF", "18446744073709551615")]
    public void A_hex_serial_names_the_stored_decimal_serial_of_its_board(string hex, string expected) =>
        Assert.Equal(expected, DeviceSerials.HexToDecimal(hex));

    [Theory]
    [InlineData("10000000000000000")] // more than 64 bits
    [InlineData("0x400")]
    [InlineData("7E28-1591")]
    [InlineData("")]
    [InlineData(null)]
    public void A_text_that_is_not_a_64_bit_hex_number_names_no_serial(string? hex) =>
        Assert.Null(DeviceSerials.HexToDecimal(hex));

    [Theory]
    [InlineData(BenchDecimal)]
    [InlineData("1024")]
    [InlineData("400")]
    public void The_hex_form_reads_back_as_the_same_stored_serial(string stored) =>
        Assert.Equal(stored, DeviceSerials.HexToDecimal(DeviceSerials.DecimalToHex(stored)));

    #endregion

    #region ToDisplay

    [Theory]
    // The bench Nq1: decimal as stored, hex as *IDN? reports it.
    [InlineData(BenchDecimal, BenchIdnHex)]
    // The example in issue #493.
    [InlineData("9090642310508636305", "7E2873046200E891")]
    // Zero-padded to the full 16 digits, as "%016llX" does.
    [InlineData("1024", "0000000000000400")]
    [InlineData("0", "0000000000000000")]
    [InlineData("18446744073709551615", "FFFFFFFFFFFFFFFF")]
    public void A_decimal_serial_is_shown_as_the_IDN_hex_form(string stored, string expected)
    {
        Assert.Equal(expected, DeviceSerials.ToDisplay(stored));
    }

    /// <summary>
    /// Issue #836 review: 16 digits with a leading zero is the firmware's padded hex, as an SD import
    /// stored it before Core 2.0. Core never writes a decimal serial that way, so it shows unchanged.
    /// </summary>
    [Theory]
    [InlineData("0000000000000400", "0000000000000400")]
    [InlineData("07e2815916200e89", "07E2815916200E89")]
    // Not 16 characters, or not hex: read as before.
    [InlineData("000000000000400", "0000000000000190")]
    [InlineData("0000000000000-40", "0000000000000-40")]
    public void A_padded_hex_serial_is_shown_unchanged(string stored, string expected)
    {
        Assert.Equal(expected, DeviceSerials.ToDisplay(stored));
    }

    [Theory]
    // Not numbers at all: a USB descriptor, a placeholder, a test fixture.
    [InlineData("SN-0001")]
    [InlineData("Unknown")]
    [InlineData("DAQiFi-Nq1-0004104")]
    // Already hex with a letter in it, as the header of an SD-card log stores it: shown as written.
    // A hex serial made only of digits cannot be told from decimal; see the DeviceSerials remarks.
    [InlineData(BenchIdnHex)]
    // Not a plain base-10 number: sign, padding, separators, and a value past 64 bits.
    [InlineData("-1")]
    [InlineData(" 1024")]
    [InlineData("1,024")]
    [InlineData("18446744073709551616")]
    [InlineData("")]
    public void A_serial_that_is_not_a_plain_decimal_number_is_shown_unchanged(string stored)
    {
        Assert.Equal(stored, DeviceSerials.ToDisplay(stored));
    }

    [Fact]
    public void A_missing_serial_is_shown_as_an_empty_string()
    {
        Assert.Equal(string.Empty, DeviceSerials.ToDisplay(null));
    }

    [Theory]
    [InlineData(BenchDecimal, "...E898")]
    [InlineData("SN-0001", "...0001")]
    [InlineData("A104", "A104")]
    [InlineData(null, "")]
    public void The_short_form_is_the_last_four_characters_of_the_display_form(string? stored, string expected)
    {
        Assert.Equal(expected, DeviceSerials.ToShortDisplay(stored));
    }

    #endregion

    #region Matching — two stored serials (review thread on DeviceSerials.cs)

    /// <summary>
    /// The defect the review found. A 16-digit hex serial that has only digits in it is also a
    /// valid decimal number. Core's <c>DeviceIdentity</c> reads such a value as decimal first, so
    /// the hex form of stored serial <c>1024</c> (<c>0000000000000400</c>) was read as <c>400</c>:
    /// the correct board was rejected and board <c>400</c> was accepted. Core 1.9.1 has no way to
    /// say which format a value is in.
    /// </summary>
    /// <remarks>
    /// The profile matcher, the drawer and the notice de-duplication all compare one stored serial
    /// with another. A stored serial is decimal text that the app wrote, so it is compared as text
    /// and never read as hex. The hex text of board <c>1024</c>, copied into a saved profile,
    /// therefore selects no board by serial, and never board <c>400</c> by serial. Matching that
    /// copied text to board <c>1024</c> needs a format the app can identify: issue #553.
    /// </remarks>
    [Theory]
    [InlineData("400", "0000000000000400")]
    [InlineData("0000000000000400", "400")]
    [InlineData("1024", "0000000000000400")]
    public void A_stored_serial_is_never_read_as_hex(string left, string right)
    {
        Assert.False(DeviceSerials.SameDevice(left, right));
    }

    [Theory]
    // Two real boards: stored serials of different boards are different text.
    [InlineData(BenchDecimal, "9090642310508636305")]
    [InlineData(BenchIdnHex, "7E2873046200E891")]
    public void The_stored_serials_of_two_different_boards_are_not_the_same_device(string left, string right)
    {
        Assert.False(DeviceSerials.SameDevice(left, right));
    }

    /// <summary>
    /// Two stored serials compare by the rule <c>main</c> had before #493: equal text, without
    /// regard to case. That is exact for every serial the app stores, because each one is the
    /// base-10 text of one <c>ulong</c>, which has exactly one spelling.
    /// </summary>
    [Theory]
    [InlineData(BenchDecimal, BenchDecimal, true)]
    [InlineData("sn-0001", "SN-0001", true)]
    [InlineData(null, null, true)]
    [InlineData("", "", true)]
    [InlineData(null, BenchDecimal, false)]
    [InlineData(BenchDecimal, null, false)]
    [InlineData("", BenchDecimal, false)]
    [InlineData(" ", "", false)]
    [InlineData("007", "7", false)]
    public void Two_stored_serials_keep_the_rule_from_before_493(string? left, string? right, bool expected)
    {
        Assert.Equal(expected, DeviceSerials.SameDevice(left, right));
    }

    #endregion

    #region The converter, and every serial binding goes through it

    [Theory]
    [InlineData(BenchDecimal, BenchIdnHex)]
    [InlineData("SN-0001", "SN-0001")]
    [InlineData(null, "")]
    public void The_converter_applies_the_display_rule(string? stored, string expected)
    {
        var converter = new SerialDisplayConverter();

        Assert.Equal(expected, converter.Convert(stored, typeof(string), null, CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// The binding paths that carry a stored serial to the screen. <c>DeviceSerialNo</c> is the
    /// device, channel and profile property; <c>SerialNo</c> is the new-profile row; and
    /// <c>SerialNumber</c> is the device tile.
    /// </summary>
    private static readonly string[] SerialMembers = ["DeviceSerialNo", "SerialNo", "SerialNumber"];

    /// <summary>
    /// Every binding to a serial member goes through <c>SerialDisplay</c>. A new view that binds a
    /// serial without it would show the decimal form again, and nothing else would notice — the
    /// build is green and the stored value is right. Logged Data is no exception since issue #836:
    /// it shows the device label and the hex serial (<c>DeviceLegendGroup.SerialDisplay</c>), the
    /// form the live screens show.
    /// </summary>
    /// <remarks>
    /// The markup is parsed, not grepped, so a comment that mentions a binding cannot count as one.
    /// </remarks>
    [Fact]
    public void Every_binding_to_a_serial_goes_through_the_display_converter()
    {
        var (bindings, unconverted) = SerialBindings();

        Assert.True(
            unconverted.Count == 0,
            "Serial bindings that show the stored form:" + Environment.NewLine + string.Join(Environment.NewLine, unconverted));

        // Positive control: the walk must find the serial bindings it is guarding. There are 11 today
        // (connection dialog 2, profiles desktop and mobile 4, devices desktop and mobile 4, live
        // legend 1); the bound is far enough below that to survive churn while still failing if the
        // walk collapses.
        Assert.True(bindings >= 8, $"Only {bindings} serial binding(s) were found.");
    }

    private static (int Bindings, List<string> Unconverted) SerialBindings()
    {
        var root = BindingFacts.RepoRoot();
        var bindings = 0;
        var unconverted = new List<string>();

        foreach (var path in Directory.EnumerateFiles(root, "*.axaml", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal) ||
                relative.Contains("/bin/", StringComparison.Ordinal) ||
                relative.StartsWith("third_party/", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var attribute in XDocument.Parse(File.ReadAllText(path)).Descendants().Attributes())
            {
                var value = attribute.Value.Trim();
                if (!value.StartsWith("{Binding ", StringComparison.Ordinal))
                {
                    continue;
                }

                var bindingPath = value["{Binding ".Length..].Split([',', '}'])[0].Trim();
                var member = bindingPath.Split('.')[^1];
                if (!SerialMembers.Contains(member, StringComparer.Ordinal))
                {
                    continue;
                }

                bindings++;
                if (!value.Contains("Converter={StaticResource SerialDisplay}", StringComparison.Ordinal))
                {
                    unconverted.Add($"{relative}: {attribute.Name.LocalName}=\"{attribute.Value}\"");
                }
            }
        }

        return (bindings, unconverted);
    }

    #endregion

    #region The code-built display strings

    [Fact]
    public void The_summary_section_header_shows_the_hex_serial()
    {
        var summary = new SummaryLogger.DeviceSummary("Nq1", BenchDecimal, null!, "-");

        Assert.Equal($"Nq1  (S/N {BenchIdnHex})", summary.Title);
        Assert.Equal(BenchDecimal, summary.SerialNumber);
    }

    [Fact]
    public void The_duplicate_device_dialog_shows_the_hex_serial()
    {
        var existing = new RecordingStreamingDevice(BenchDecimal);
        var incoming = new RecordingStreamingDevice(BenchDecimal);

        var dialog = new DuplicateDeviceDialogViewModel(existing, incoming, "USB", "WiFi");

        Assert.StartsWith($"This device (S/N: {BenchIdnHex}) is already connected via USB.", dialog.Message);
        Assert.Equal(BenchDecimal, dialog.DeviceSerialNumber);
    }

    #endregion
}
