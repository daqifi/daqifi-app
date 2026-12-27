using System.Text;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Microsoft.EntityFrameworkCore;
using OxyPlot;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Pins the device label in Logged Data (issue #836): the legend group's header, the statistics
/// row and the tracker name a device as the live screens do, "Nyquist 1 E898" (the type from the
/// stored part number and the last four characters of the hex serial), not "...4104", the tail of
/// the stored decimal serial.
/// </summary>
/// <remarks>
/// <para>
/// PR #551 (issue #493) kept the stored text in Logged Data, because an SD import could store the
/// serial as hex and the row keeps no record of the format. Core 2.0 stores an imported serial as
/// the same decimal a live session stores, so the hex form is now right for both. A session imported
/// before Core 2.0 holds hex text with a letter, which is not a decimal number and so shows
/// unchanged. Only an all-digit hex serial from such an old import shows a wrong tail.
/// </para>
/// <para>
/// Each test goes from the real writer (the SD importer or the live sample writer) through the
/// database and <see cref="SessionDataRepository.LoadInitialSession"/>, which reads the stored device
/// name, to the members Logged Data binds: <see cref="DeviceLegendGroup.DeviceLabel"/>,
/// <see cref="LoggedSeriesLegendItem.DeviceLabel"/> and the tracker text that
/// <see cref="PlotModelFactory.CreateChannelSeries"/> builds.
/// </para>
/// </remarks>
public sealed class LoggedDataSerialTextTests : IDisposable
{
    private const string BenchDecimal = "9090539562006014104";
    private const string BenchIdnHex = "7E2815916200E898";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "logged-serial-" + Guid.NewGuid().ToString("N"));

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    public LoggedDataSerialTextTests()
    {
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(Factory(), DatabasePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>The issue's case: a live recording of the bench board stores "Nq1" and the decimal serial.</summary>
    [Fact]
    public void A_live_recorded_session_names_the_device_as_the_live_screens_do()
    {
        AddLiveSample(1, "Nq1", BenchDecimal);

        AssertLoggedDataShows(1, "Nyquist 1 E898");
    }

    /// <summary>
    /// The bench board's SD log. Core 2.0 stores the decimal serial, the same text a live recording
    /// stores, so the two sessions show the same label.
    /// </summary>
    [Fact]
    public async Task An_SD_card_session_shows_the_label_a_live_session_of_the_board_shows()
    {
        var id = await ImportCsvWithSerial(BenchIdnHex);

        AssertLoggedDataShows(id, "Nyquist 1 E898");
    }

    /// <summary>
    /// The reviewer's case on PR #551: an SD-card header serial made only of digits. It is hex, as the
    /// firmware writes it; Core 2.0 stores its decimal value (0x400 is 1024), and the label shows the
    /// hex form again.
    /// </summary>
    [Fact]
    public async Task An_SD_card_session_with_an_all_digit_hex_serial_shows_that_hex_serial()
    {
        var id = await ImportCsvWithSerial("0000000000000400");

        AssertLoggedDataShows(id, "Nyquist 1 0400");
    }

    /// <summary>A session imported before Core 2.0 holds the hex text with a letter; it shows unchanged.</summary>
    [Fact]
    public void A_session_that_stored_hex_text_shows_it_unchanged()
    {
        AddLiveSample(1, "Nq1", BenchIdnHex);

        AssertLoggedDataShows(1, "Nyquist 1 E898");
    }

    /// <summary>
    /// Issue #836 review: an SD import from before Core 2.0 stored the header's padded hex text
    /// (<c>0000000000000400</c>). Read as decimal it would show <c>0190</c>; it shows its own tail,
    /// as before, and the tooltip shows the stored hex unchanged.
    /// </summary>
    [Fact]
    public void An_old_import_that_stored_a_padded_hex_serial_keeps_its_tail()
    {
        AddLiveSample(1, "Nyquist 1", "0000000000000400");

        AssertLoggedDataShows(1, "Nyquist 1 0400");
        Assert.Equal("0000000000000400", new DeviceLegendGroup("0000000000000400").SerialDisplay);
        // No serial: no tooltip, not an empty one.
        Assert.Null(new DeviceLegendGroup("").SerialDisplay);
        Assert.Null(new DeviceLegendGroup("Unknown").SerialDisplay);
    }

    /// <summary>A label the session stored at its start wins over the one made from the stored name.</summary>
    [Fact]
    public void The_rate_line_prefers_the_label_the_session_stored()
    {
        var session = new LoggingSession
        {
            DeviceMetadata =
            [
                new SessionDeviceMetadata { DeviceSerialNo = BenchDecimal, DeviceName = "DAQiFi-95AC", DeviceLabel = "Kiln rig", SamplingFrequencyHz = 100 },
                new SessionDeviceMetadata { DeviceSerialNo = "9090642310508636305", DeviceName = "Nq1", SamplingFrequencyHz = 1000 },
            ],
        };

        Assert.Equal("Kiln rig: 100 Hz · Nyquist 1 E891: 1 kHz", session.FrequencyDisplay);
    }

    /// <summary>The session list's rate line names each device of a multi-device session by its label.</summary>
    [Fact]
    public void A_multi_device_session_names_each_rate_by_the_device_label()
    {
        var session = new LoggingSession
        {
            DeviceMetadata =
            [
                new SessionDeviceMetadata { DeviceSerialNo = BenchDecimal, DeviceName = "Nq1", SamplingFrequencyHz = 100 },
                new SessionDeviceMetadata { DeviceSerialNo = "9090642310508636305", DeviceName = "Nq1", SamplingFrequencyHz = 1000 },
            ],
        };

        Assert.Equal("Nyquist 1 E898: 100 Hz · Nyquist 1 E891: 1 kHz", session.FrequencyDisplay);
    }

    /// <summary>A legend item or group made with no stored device name still shows the hex tail.</summary>
    [Fact]
    public void A_label_with_no_stored_name_uses_the_serial_alone()
    {
        var (_, legendItem) = new PlotModelFactory().CreateChannelSeries(
            "AI0", BenchDecimal, Daqifi.Core.Channel.ChannelType.Analog, "#FFD32F2F", new PlotModel(), null);

        Assert.Equal("Device E898", legendItem.DeviceLabel);
        Assert.Equal("Device E898", new DeviceLegendGroup(BenchDecimal).DeviceLabel);
        Assert.Equal(BenchIdnHex, new DeviceLegendGroup(BenchDecimal).SerialDisplay);
    }

    /// <summary>A brace in a stored name does not break the tracker: OxyPlot formats its text on each hover.</summary>
    [Fact]
    public void A_brace_in_a_stored_name_does_not_break_the_tracker()
    {
        var (series, legendItem) = new PlotModelFactory().CreateChannelSeries(
            "AI0", "AB12", Daqifi.Core.Channel.ChannelType.Analog, "#FFD32F2F", new PlotModel(), null, "Rig {1}");

        Assert.Equal("Rig {1}", legendItem.DeviceLabel);
        Assert.StartsWith(
            "AI0 (Rig (1))\n",
            StringHelper.Format(System.Globalization.CultureInfo.InvariantCulture, series.TrackerFormatString, new DataPoint(1, 2), "AI0", "Time", 1.0, "Analog", 2.0));
    }

    private void AssertLoggedDataShows(int sessionId, string expectedLabel)
    {
        var channel = Assert.Single(
            new SessionDataRepository(Factory(), new RecordingAppLogger()).LoadInitialSession(sessionId).Channels);
        var (series, legendItem) = new PlotModelFactory().CreateChannelSeries(
            channel.ChannelName, channel.DeviceSerialNo, channel.Type, channel.Color, new PlotModel(), null,
            DeviceLabels.ForStored(channel.DeviceName, channel.DeviceSerialNo));
        var group = new DeviceLegendGroup(legendItem.DeviceSerialNo, legendItem.DeviceLabel);

        Assert.Equal(expectedLabel, legendItem.DeviceLabel);
        Assert.Equal(expectedLabel, group.DeviceLabel);
        Assert.StartsWith($"{{0}} ({expectedLabel})", series.TrackerFormatString);

        // The identity the legend keys on is still the stored value.
        Assert.Equal(channel.DeviceSerialNo, group.DeviceSerialNo);
        Assert.Equal(channel.DeviceSerialNo, legendItem.DeviceSerialNo);
    }

    private void AddLiveSample(int sessionId, string deviceName, string serial)
    {
        using (var context = Factory().CreateDbContext())
        {
            // The device row the session start writes. Since #994 the samples of a device with a
            // serial do not store the device name, and Logged Data reads it from here.
            context.Sessions.Add(new LoggingSession
            {
                ID = sessionId,
                Name = "Live",
                SessionStart = DateTime.UtcNow,
                DeviceMetadata = [new SessionDeviceMetadata { DeviceSerialNo = serial, DeviceName = deviceName, SamplingFrequencyHz = 100 }],
            });
            context.SaveChanges();
        }

        using var writer = new SessionSampleWriter(Factory(), new RecordingAppLogger());
        writer.Add(new DataSample
        {
            LoggingSessionID = sessionId,
            Value = 1.5,
            TimestampTicks = DateTime.UtcNow.Ticks,
            DeviceName = deviceName,
            ChannelName = "AI0",
            DeviceSerialNo = serial,
            Color = "#FF2196F3",
        });
        writer.WaitForIdle(TimeSpan.FromSeconds(10));
    }

    private async Task<int> ImportCsvWithSerial(string serial)
    {
        var path = Path.Combine(_directory, "log_20261111_120000.csv");
        File.WriteAllText(
            path,
            "# Device: Nyquist 1\n" +
            $"# Serial Number: {serial}\n" +
            "# Timestamp Tick Rate: 50000000 Hz\n" +
            "ain0_ts,ain0_val\n" +
            "1000,100\n" +
            "2000,101\n",
            Encoding.ASCII);

        var result = await new SdCardSessionImporter(
            Factory(), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, new RecordingAppLogger()).ImportFromFileAsync(path);

        Assert.True(result.SessionPersisted);
        return result.Session.ID;
    }

    private IDbContextFactory<LoggingContext> Factory() => TestDatabase.Contexts(DatabasePath);
}
