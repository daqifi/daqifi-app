using System.Xml.Linq;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Models;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Models;

/// <summary>
/// Issue #999: the settings file keeps the name, the scaling and the colour of each input, by
/// serial number, so they survive a restart. The file stays readable for the other settings when an
/// entry is damaged or cannot be written.
/// </summary>
public sealed class DaqifiSettingsChannelSettingsTests : IDisposable
{
    private static readonly ChannelUserSettings TempProbe = new("Temp probe", "x * 100", true, "#ff7b1fa2");

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "channel-settings-file-" + Guid.NewGuid().ToString("N"));

    private string SettingsPath => Path.Combine(_directory, "DAQifiConfiguration.xml");

    private DaqifiSettings NewSettings() => new(SettingsPath);

    public DaqifiSettingsChannelSettingsTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>
    /// A profile changes the settings of many inputs at once (#999). The file is written one time, at
    /// the end, also when a change throws. A later change is saved at once again.
    /// </summary>
    [Fact]
    public void Many_changes_at_once_are_saved_one_time_at_the_end()
    {
        var settings = NewSettings();
        var before = File.ReadAllText(SettingsPath);

        Assert.Throws<InvalidOperationException>(() => settings.SaveChannelSettingsOnce(() =>
        {
            settings.RememberChannelSettings("SN-999", ChannelType.Analog, 1, TempProbe);
            settings.RememberChannelSettings("SN-999", ChannelType.Analog, 2, TempProbe);
            Assert.Equal(before, File.ReadAllText(SettingsPath));
            throw new InvalidOperationException();
        }));

        Assert.Equal(TempProbe, NewSettings().RememberedChannelSettings("SN-999", ChannelType.Analog, 1));
        Assert.Equal(TempProbe, NewSettings().RememberedChannelSettings("SN-999", ChannelType.Analog, 2));

        settings.RememberChannelSettings("SN-999", ChannelType.Analog, 2, null);
        Assert.Null(NewSettings().RememberedChannelSettings("SN-999", ChannelType.Analog, 2));
    }

    [Fact]
    public void The_settings_of_an_input_survive_a_restart()
    {
        NewSettings().RememberChannelSettings("SN-999", ChannelType.Analog, 1, TempProbe);

        var restarted = NewSettings();

        Assert.Equal(TempProbe, restarted.RememberedChannelSettings("SN-999", ChannelType.Analog, 1));
        Assert.Equal(TempProbe, restarted.RememberedChannelSettings("sn-999", ChannelType.Analog, 1)); // serial without case
        Assert.Null(restarted.RememberedChannelSettings("SN-999", ChannelType.Digital, 1));
        Assert.Null(restarted.RememberedChannelSettings("SN-999", ChannelType.Analog, 2));
        Assert.Null(restarted.RememberedChannelSettings("SN-OTHER", ChannelType.Analog, 1));
    }

    [Fact]
    public void An_entry_without_an_expression_or_a_colour_survives_a_restart()
    {
        var renamed = new ChannelUserSettings("Pump", null, false, null);
        NewSettings().RememberChannelSettings("SN-999", ChannelType.Digital, 3, renamed);

        Assert.Equal(renamed, NewSettings().RememberedChannelSettings("SN-999", ChannelType.Digital, 3));
    }

    [Fact]
    public void Null_forgets_the_entry_and_the_file_has_no_channel_settings_left()
    {
        var settings = NewSettings();
        settings.RememberChannelSettings("SN-999", ChannelType.Analog, 1, TempProbe);

        settings.RememberChannelSettings("SN-999", ChannelType.Analog, 1, null);

        Assert.Null(NewSettings().RememberedChannelSettings("SN-999", ChannelType.Analog, 1));
        Assert.Null(XElement.Load(SettingsPath).Element("ChannelSettings"));
    }

    [Fact]
    public void A_device_without_a_serial_number_records_nothing()
    {
        var settings = NewSettings();

        settings.RememberChannelSettings(" ", ChannelType.Analog, 1, TempProbe);

        Assert.Null(settings.RememberedChannelSettings(" ", ChannelType.Analog, 1));
        Assert.Null(XElement.Load(SettingsPath).Element("ChannelSettings"));
    }

    /// <summary>A file from a build before #999 has no channel settings, and that is not damage.</summary>
    [Fact]
    public void An_older_file_keeps_its_other_settings_when_an_input_is_recorded()
    {
        File.WriteAllText(SettingsPath,
            "<DAQifiSettings><CsvDelimiter chosenByUser=\"true\">;</CsvDelimiter>" +
            "<StreamingFrequencies lastChosenHz=\"500\"><Device serial=\"SN-999\" hz=\"200\" /></StreamingFrequencies>" +
            "</DAQifiSettings>");

        NewSettings().RememberChannelSettings("SN-999", ChannelType.Analog, 1, TempProbe);

        var restarted = NewSettings();
        Assert.Equal(";", restarted.CsvDelimiter);
        Assert.Equal(200, restarted.RememberedStreamingFrequency("SN-999"));
        Assert.Equal(TempProbe, restarted.RememberedChannelSettings("SN-999", ChannelType.Analog, 1));
        Assert.Empty(Directory.GetFiles(_directory, "*.corrupt-*"));
    }

    /// <summary>A hand-edited entry that cannot be read is skipped, and the others are kept.</summary>
    [Fact]
    public void A_damaged_entry_is_skipped()
    {
        File.WriteAllText(SettingsPath,
            "<DAQifiSettings><CsvDelimiter>,</CsvDelimiter><ChannelSettings>" +
            "<Channel type=\"Analog\" index=\"0\" name=\"No serial\" />" +
            "<Channel serial=\"SN-999\" type=\"Pressure\" index=\"0\" name=\"Bad type\" />" +
            "<Channel serial=\"SN-999\" type=\"Analog\" index=\"-1\" name=\"Bad index\" />" +
            "<Channel serial=\"SN-999\" type=\"Analog\" index=\"2\" />" +
            "<Channel serial=\"SN-999\" type=\"Analog\" index=\"1\" name=\"Temp probe\" scaleExpression=\"x * 100\" scalingActive=\"yes\" />" +
            "</ChannelSettings></DAQifiSettings>");

        var settings = NewSettings();

        Assert.Equal(new ChannelUserSettings("Temp probe", "x * 100", false, null),
            settings.RememberedChannelSettings("SN-999", ChannelType.Analog, 1));
        Assert.Null(settings.RememberedChannelSettings("SN-999", ChannelType.Analog, 2));
        Assert.Null(settings.RememberedChannelSettings("SN-999", ChannelType.Analog, 0));
        Assert.Empty(Directory.GetFiles(_directory, "*.corrupt-*"));
    }

    /// <summary>
    /// A name with a character that XML does not allow would make every later save fail. That
    /// input is not saved, and the file still saves the others.
    /// </summary>
    [Fact]
    public void A_name_that_XML_cannot_hold_is_not_saved_and_the_others_still_are()
    {
        var settings = NewSettings();
        settings.RememberChannelSettings("SN-999", ChannelType.Analog, 0, new ChannelUserSettings("Bad\u0001name", null, false, null));
        settings.RememberChannelSettings("SN-999", ChannelType.Analog, 1, TempProbe);

        var restarted = NewSettings();

        Assert.Null(restarted.RememberedChannelSettings("SN-999", ChannelType.Analog, 0));
        Assert.Equal(TempProbe, restarted.RememberedChannelSettings("SN-999", ChannelType.Analog, 1));
    }

    /// <summary>
    /// Two copies of the app read the file at their start, so each has the other's later changes only
    /// in the file. A save wrote the whole memory of its own copy, which put back the old scaling.
    /// </summary>
    [Fact]
    public void A_save_keeps_what_another_copy_of_the_app_saved()
    {
        var copyA = NewSettings();
        var copyB = NewSettings();
        copyA.RememberChannelSettings("SN-A", ChannelType.Analog, 0, TempProbe);
        copyA.RememberStreamingFrequency("SN-A", 200);
        copyA.RememberRecentWifiDevice(Recent("SN-A", 1));
        copyA.ReceiveBetaUpdates = true;
        copyA.CsvDelimiter = ";";

        copyB.RememberStreamingFrequency("SN-B", 500);
        copyB.RememberChannelSettings("SN-A", ChannelType.Analog, 1, TempProbe);
        copyB.RememberRecentWifiDevice(Recent("SN-B", 2));

        var restarted = NewSettings();
        Assert.Equal(TempProbe, restarted.RememberedChannelSettings("SN-A", ChannelType.Analog, 0));
        Assert.Equal(TempProbe, restarted.RememberedChannelSettings("SN-A", ChannelType.Analog, 1));
        Assert.Equal(200, restarted.RememberedStreamingFrequency("SN-A"));
        Assert.Equal(500, restarted.RememberedStreamingFrequency("SN-B"));
        Assert.Equal(["SN-B", "SN-A"], restarted.RecentWifiDevices.Select(d => d.SerialNumber));
        Assert.True(restarted.ReceiveBetaUpdates);
        Assert.Equal(";", restarted.CsvDelimiter);
        Assert.False(restarted.CsvDelimiterIsFirstLaunchDefault);
    }

    /// <summary>A copy changes or forgets the entry of an input also when another copy wrote it.</summary>
    [Fact]
    public void A_later_change_of_the_same_input_replaces_the_entry_of_another_copy()
    {
        NewSettings().RememberChannelSettings("SN-A", ChannelType.Analog, 0, TempProbe);
        var copyA = NewSettings();
        var copyB = NewSettings();
        copyA.RememberChannelSettings("SN-A", ChannelType.Analog, 0, TempProbe with { ScaleExpression = "x * 3" });

        copyB.RememberChannelSettings("sn-a", ChannelType.Analog, 0, TempProbe with { ScaleExpression = "x * 4" });
        Assert.Equal("x * 4", NewSettings().RememberedChannelSettings("SN-A", ChannelType.Analog, 0)?.ScaleExpression);
        Assert.Single(XElement.Load(SettingsPath).Element("ChannelSettings")!.Elements());

        copyA.RememberChannelSettings("SN-A", ChannelType.Analog, 0, null);
        Assert.Null(NewSettings().RememberedChannelSettings("SN-A", ChannelType.Analog, 0));
    }

    /// <summary>
    /// A file that another program held at the start is a good file. This run uses the defaults, and
    /// its first save replaced the settings of every board with them.
    /// </summary>
    [Fact]
    public void A_file_that_could_not_be_read_at_the_start_keeps_its_settings_when_this_run_saves()
    {
        NewSettings().RememberChannelSettings("SN-A", ChannelType.Analog, 0, TempProbe);
        DaqifiSettings started;
        using (new FileStream(SettingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            started = NewSettings();
        }

        Assert.Null(started.RememberedChannelSettings("SN-A", ChannelType.Analog, 0)); // the read did fail
        started.RememberStreamingFrequency("SN-B", 500);

        var restarted = NewSettings();
        Assert.Equal(TempProbe, restarted.RememberedChannelSettings("SN-A", ChannelType.Analog, 0));
        Assert.Equal(500, restarted.RememberedStreamingFrequency("SN-B"));
    }

    /// <summary>
    /// A save that cannot read the file writes nothing, because it cannot know what it would replace.
    /// The change is not lost: the next save that works writes it too.
    /// </summary>
    [Theory]
    [InlineData(true)] // another copy of the app saves at that moment
    [InlineData(false)] // another program holds the file itself
    public void A_change_that_could_not_be_saved_goes_with_the_next_save(bool byWritersLock)
    {
        var settings = NewSettings();
        settings.RememberStreamingFrequency("SN-B", 500);
        using (byWritersLock
                   ? AppDataFile.HoldWriteLock(SettingsPath)
                   : new FileStream(SettingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            settings.RememberChannelSettings("SN-A", ChannelType.Analog, 0, TempProbe);
        }

        Assert.Null(NewSettings().RememberedChannelSettings("SN-A", ChannelType.Analog, 0));
        settings.RememberStreamingFrequency("SN-B", 100);

        Assert.Equal(TempProbe, NewSettings().RememberedChannelSettings("SN-A", ChannelType.Analog, 0));
        Assert.Equal(100, NewSettings().RememberedStreamingFrequency("SN-B"));
    }

    /// <summary>A file deleted during the run is written again with all that this run knows.</summary>
    [Fact]
    public void A_file_that_is_gone_is_written_again_in_full()
    {
        var settings = NewSettings();
        settings.RememberChannelSettings("SN-A", ChannelType.Analog, 0, TempProbe);
        File.Delete(SettingsPath);

        settings.RememberStreamingFrequency("SN-B", 500);

        Assert.Equal(TempProbe, NewSettings().RememberedChannelSettings("SN-A", ChannelType.Analog, 0));
        Assert.Equal(500, NewSettings().RememberedStreamingFrequency("SN-B"));
    }

    private static RecentWifiDevice Recent(string serial, int minute) =>
        new(serial, "Nyquist 1", "192.0.2.7", 9760, new DateTime(2026, 1, 1, 0, minute, 0, DateTimeKind.Utc));
}
