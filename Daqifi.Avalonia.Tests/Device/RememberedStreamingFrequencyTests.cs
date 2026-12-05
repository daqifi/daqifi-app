using System.Xml.Linq;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Core.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Issue #770, second half: the app remembers the last rate the user chose and starts the next
/// connect at it. The order is the default, then the remembered rate, then a profile (the profile
/// half is in <c>ProfileActivationTests</c>). The remembered rate is held to the device maximum,
/// and the cap of the enabled channel set changes the device rate only, never the choice.
/// </summary>
/// <remarks>
/// Each test has its own settings file in its own temp directory and its own
/// <see cref="ConnectionManager"/>, so no test shares a remembered rate with another.
/// </remarks>
public sealed class RememberedStreamingFrequencyTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "rate-memory-" + Guid.NewGuid().ToString("N"));

    private string SettingsPath => Path.Combine(_directory, "DAQifiConfiguration.xml");

    private DaqifiSettings NewSettings() => new(SettingsPath);

    public RememberedStreamingFrequencyTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private static ConnectionManager NewManager(DaqifiSettings? settings) =>
        new(() => new List<IChannel>(), _ => { }, action => action(), settings);

    private static DroppableTestDevice Device(string serial, int maxHz = 22000)
    {
        var device = new DroppableTestDevice(serial, ConnectionType.Usb) { PretendConnectSucceeds = true };
        device.Metadata = device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = maxHz } };
        return device;
    }

    private static async Task<int> RateAfterConnect(DaqifiSettings? settings, DroppableTestDevice device)
    {
        var result = await NewManager(settings).Connect(device);
        Assert.True(result.IsConnected);
        return device.StreamingFrequency;
    }

    #region The settings file
    [Fact]
    public void Nothing_is_remembered_until_the_user_chooses_a_rate()
    {
        var settings = NewSettings();

        Assert.Null(settings.RememberedStreamingFrequency("SN-A"));
        Assert.Null(settings.RememberedStreamingFrequency(null));
        Assert.Null(XElement.Load(SettingsPath).Element("StreamingFrequencies"));
    }

    [Fact]
    public void A_chosen_rate_survives_a_restart_for_its_device_and_for_every_other_device()
    {
        var settings = NewSettings();
        settings.RememberStreamingFrequency("SN-A", 500);
        settings.RememberStreamingFrequency("SN-B", 2000);

        var reloaded = NewSettings();

        Assert.Equal(500, reloaded.RememberedStreamingFrequency("SN-A"));
        Assert.Equal(500, reloaded.RememberedStreamingFrequency("sn-a"));
        Assert.Equal(2000, reloaded.RememberedStreamingFrequency("SN-B"));
        // A device with no rate of its own gets the last rate chosen for any device.
        Assert.Equal(2000, reloaded.RememberedStreamingFrequency("SN-NEW"));
        Assert.Equal(2000, reloaded.RememberedStreamingFrequency(null));
    }

    [Fact]
    public void A_rate_chosen_with_no_serial_number_is_remembered_for_every_device_only()
    {
        var settings = NewSettings();
        settings.RememberStreamingFrequency("SN-A", 500);
        settings.RememberStreamingFrequency(null, 50);

        var reloaded = NewSettings();

        Assert.Equal(500, reloaded.RememberedStreamingFrequency("SN-A"));
        Assert.Equal(50, reloaded.RememberedStreamingFrequency("SN-NEW"));
    }

    [Fact]
    public void The_rate_and_the_csv_delimiter_do_not_overwrite_each_other()
    {
        var settings = NewSettings();
        settings.CsvDelimiter = ";";
        settings.RememberStreamingFrequency("SN-A", 500);

        var afterRate = NewSettings();
        Assert.Equal(";", afterRate.CsvDelimiter);
        Assert.False(afterRate.CsvDelimiterIsFirstLaunchDefault);

        afterRate.CsvDelimiter = ",";

        var afterDelimiter = NewSettings();
        Assert.Equal(",", afterDelimiter.CsvDelimiter);
        Assert.Equal(500, afterDelimiter.RememberedStreamingFrequency("SN-A"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void A_rate_below_one_hertz_is_not_remembered(int hz)
    {
        var settings = NewSettings();
        settings.RememberStreamingFrequency("SN-A", hz);

        Assert.Null(settings.RememberedStreamingFrequency("SN-A"));
        Assert.Null(NewSettings().RememberedStreamingFrequency("SN-A"));
    }

    [Fact]
    public void A_hand_edited_entry_that_is_not_a_rate_is_skipped_and_the_file_is_kept()
    {
        File.WriteAllText(SettingsPath,
            """
            <DAQifiSettings>
              <CsvDelimiter chosenByUser="true">;</CsvDelimiter>
              <StreamingFrequencies lastChosenHz="0">
                <Device serial="SN-A" hz="fast" />
                <Device hz="300" />
                <Device serial="SN-B" hz="250" />
                <Device serial="SN-C" hz="-1" />
              </StreamingFrequencies>
            </DAQifiSettings>
            """);

        var settings = NewSettings();

        Assert.Equal(";", settings.CsvDelimiter);
        Assert.Equal(250, settings.RememberedStreamingFrequency("SN-B"));
        Assert.Null(settings.RememberedStreamingFrequency("SN-A"));
        Assert.Null(settings.RememberedStreamingFrequency("SN-C"));
        Assert.Null(settings.RememberedStreamingFrequency(null));
        Assert.Empty(Directory.GetFiles(_directory, "*.corrupt-*"));
    }
    #endregion

    #region The order on connect: default, then the remembered rate
    [Fact]
    public async Task A_device_connects_at_the_default_when_the_user_never_chose_a_rate()
    {
        Assert.Equal(
            AbstractStreamingDevice.DefaultStreamingFrequency,
            await RateAfterConnect(NewSettings(), Device("SN-A")));
    }

    [Fact]
    public async Task A_device_connects_at_the_rate_last_chosen_for_it()
    {
        var settings = NewSettings();
        settings.RememberStreamingFrequency("SN-A", 500);
        settings.RememberStreamingFrequency("SN-B", 2000);

        Assert.Equal(500, await RateAfterConnect(settings, Device("SN-A")));
    }

    [Fact]
    public async Task A_device_with_no_rate_of_its_own_connects_at_the_last_rate_chosen_for_any_device()
    {
        var settings = NewSettings();
        settings.RememberStreamingFrequency("SN-A", 500);
        settings.RememberStreamingFrequency("SN-B", 2000);

        Assert.Equal(2000, await RateAfterConnect(settings, Device("SN-NEW")));
    }

    [Fact]
    public async Task The_remembered_rate_is_held_to_the_device_maximum_and_stays_remembered()
    {
        var settings = NewSettings();
        settings.RememberStreamingFrequency("SN-A", 5000);

        Assert.Equal(1000, await RateAfterConnect(settings, Device("SN-A", maxHz: 1000)));
        Assert.Equal(5000, settings.RememberedStreamingFrequency("SN-A"));
    }
    #endregion

    #region Only the user's choice is remembered
    [Fact]
    public async Task The_cap_the_start_applies_does_not_replace_the_users_choice()
    {
        var settings = NewSettings();
        var shell = new DaqifiViewModel(new NullDialogService()) { StreamingFrequencyMemory = settings };
        var device = Device("SN-A");
        shell.ConnectedDevices.Add(device);
        shell.SelectedDevice = device;

        shell.SelectedStreamingFrequency = 15492;
        Assert.Equal(15492, settings.RememberedStreamingFrequency("SN-A"));

        // What HoldRateToCurrentConfigurationCap does at the start of a session on one analog input
        // of the bench Nq1: it writes the device, not the choice.
        device.StreamingFrequency = 7746;
        Assert.Equal(15492, settings.RememberedStreamingFrequency("SN-A"));

        // The next connect asks for the user's rate again; the next start caps it again.
        Assert.Equal(15492, await RateAfterConnect(NewSettings(), Device("SN-A")));
    }

    [Fact]
    public void A_choice_above_the_device_maximum_is_remembered_as_the_rate_the_device_took()
    {
        var settings = NewSettings();
        var shell = new DaqifiViewModel(new NullDialogService()) { StreamingFrequencyMemory = settings };
        var device = Device("SN-A", maxHz: 1000);
        shell.ConnectedDevices.Add(device);
        shell.SelectedDevice = device;

        shell.SelectedStreamingFrequency = 5000;

        Assert.Equal(1000, settings.RememberedStreamingFrequency("SN-A"));
    }
    #endregion
}
