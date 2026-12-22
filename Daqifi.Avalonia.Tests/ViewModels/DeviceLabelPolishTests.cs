using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using OxyPlot.Axes;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The smaller items of issue #836: the Profiles device lists (desktop and mobile) name a board by
/// the label the other screens use, the mobile session list shows the newest recording first, and
/// the Logged Data overview draws no axis labels to clip.
/// </summary>
public class DeviceLabelPolishTests
{
    /// <summary>The bench Nq1's stored decimal serial; its display form is 7E2815916200E898.</summary>
    private const string BenchSerial = "9090539562006014104";

    /// <summary>
    /// + ADD PROFILE listed the board by <see cref="IStreamingDevice.Name"/>: the part number "Nq1"
    /// over USB, "DAQiFi @ 192.168.1.30" on the phone over WiFi.
    /// </summary>
    [Fact]
    public void The_new_profile_device_list_names_a_board_by_its_short_label()
    {
        var device = new RecordingStreamingDevice(BenchSerial) { Name = "DAQiFi @ 192.168.1.30" };

        var item = new NewProfileDeviceItem { Device = device };

        Assert.Equal(device.ShortLabel, item.Name);
        Assert.Equal("Device E898", item.Name);
    }

    [Theory]
    [InlineData("Nq1", "Nq1", "Nyquist 1 E898")]
    // The phone stored the WiFi device's name; the part number still gives the type.
    [InlineData("DAQiFi @ 192.168.1.30", "Nq1", "Nyquist 1 E898")]
    // A profile entry with no part number falls back to its stored name.
    [InlineData("Nq1", "", "Nyquist 1 E898")]
    [InlineData("Bench rig", null, "Bench rig E898")]
    public void A_saved_profile_entry_names_its_board_by_type_and_hex_serial_tail(
        string deviceName, string? partName, string expected)
    {
        var entry = new ProfileDevice { DeviceName = deviceName, DevicePartName = partName!, DeviceSerialNo = BenchSerial };

        Assert.Equal(expected, entry.DeviceLabel);
    }

    /// <summary>#1415: the friendly name comes first, as on the other screens, also in the text of a refusal.</summary>
    [Theory]
    [InlineData("Kiln rig", "Kiln rig")]
    [InlineData("", "Nyquist 1 E898")]
    [InlineData(null, "Nyquist 1 E898")]
    public void A_saved_profile_entry_names_its_board_by_the_friendly_name(string? friendlyName, string expected)
    {
        var entry = new ProfileDevice { DeviceName = "Nq1", DevicePartName = "Nq1", DeviceSerialNo = BenchSerial };
        var raised = new List<string?>();
        entry.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        entry.FriendlyName = friendlyName;

        Assert.Equal(expected, entry.DeviceLabel);
        Assert.Equal(friendlyName is not null, raised.Contains(nameof(ProfileDevice.DeviceLabel)));
        Assert.StartsWith(
            $"This profile is for the device \"{expected}\" (serial number 7E2815916200E898), which is not connected.",
            ProfilesPaneViewModel.SavedDeviceNotConnectedMessage(entry));
    }

    [Fact]
    public void A_saved_profile_entry_announces_its_label_when_a_part_changes()
    {
        var entry = new ProfileDevice { DeviceName = "Nq1", DevicePartName = "Nq1", DeviceSerialNo = "1" };
        var raised = new List<string?>();
        entry.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        entry.DeviceSerialNo = BenchSerial;
        entry.DevicePartName = "Nq2";
        entry.DeviceName = "x";

        Assert.Equal(3, raised.Count(n => n == nameof(ProfileDevice.DeviceLabel)));
        Assert.Equal("Nyquist 2 E898", entry.DeviceLabel);
    }

    /// <summary>The phone listed Session_0 at the top and the new recording at the bottom.</summary>
    [Fact]
    public void The_mobile_session_list_shows_the_newest_recording_first()
    {
        var start = new DateTime(2026, 12, 5, 17, 0, 0);
        LoggingSession[] stored =
        [
            new(0, "Session 1") { SessionStart = start },
            new(1, "SD Import - old log") { SessionStart = start.AddDays(-3) },
            new(2, "Session 2") { SessionStart = start.AddMinutes(10) },
            new(3, "Session 3") { SessionStart = start.AddMinutes(10) },
        ];

        var shown = LoggingSessionListViewModel.SortNewestFirst(stored).Select(s => s.Name);

        Assert.Equal(["Session 3", "Session 2", "Session 1", "SD Import - old log"], shown);
    }

    /// <summary>
    /// The overview's value axis drew its labels into a 4 px margin, where one clipped digit showed.
    /// The axes still place the overview; they draw nothing.
    /// </summary>
    [Fact]
    public void The_logged_data_overview_draws_no_axis_labels()
    {
        var model = new PlotModelFactory().CreateMinimapPlotModel().Model;

        Assert.All(model.Axes, axis => Assert.False(axis.IsAxisVisible));
        Assert.Contains(model.Axes, a => a.Key == PlotModelFactory.MINIMAP_Y_AXIS_KEY && a.Position == AxisPosition.Left);
    }
}
