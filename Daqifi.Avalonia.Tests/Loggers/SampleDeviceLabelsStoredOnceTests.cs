using System.Text;
using Daqifi.Core.Export;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Issue #994: since this change a recorded sample of a device with a serial does not store the
/// device name or the colour. The session stores them once (<see cref="SessionDeviceMetadata"/>).
/// </summary>
/// <remarks>
/// Each test stores one recording twice in one migrated database: session 1 in the earlier form
/// (every row holds the device name and the colour, as all existing databases do), and session 2
/// through the real <see cref="SessionSampleWriter"/>, which now leaves them out. Both sessions have
/// the device rows that the session start writes. Logged Data and the CSV export must give the
/// same result for both.
/// </remarks>
public sealed class SampleDeviceLabelsStoredOnceTests : IDisposable
{
    private const int EarlierForm = 1;
    private const int NewForm = 2;

    // The device names sort the other way from the serials, so the column order shows which of the
    // two the export sorted by.
    private const string FirstName = "/dev/cu.usbmodem1101";
    private const string FirstSerial = "9090539562006014104";
    private const string SecondName = "/dev/cu.usbmodem2101";
    private const string SecondSerial = "1000000000000000001";

    private static readonly DateTime Start = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "labels-once-" + Guid.NewGuid().ToString("N"));

    private readonly IDbContextFactory<LoggingContext> _contexts;

    public SampleDeviceLabelsStoredOnceTests()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        _contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(_contexts, path);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>The new form is smaller: the rows hold no device name and no colour.</summary>
    [Fact]
    public void The_new_form_stores_no_device_name_and_no_colour_on_the_rows()
    {
        StoreBothForms();

        using var context = _contexts.CreateDbContext();
        Assert.All(
            context.Samples.Where(s => s.LoggingSessionID == NewForm).ToList(),
            row => Assert.Equal((string.Empty, string.Empty), (row.DeviceName, row.Color)));
        Assert.All(
            context.Samples.Where(s => s.LoggingSessionID == EarlierForm).ToList(),
            row => Assert.NotEqual(string.Empty, row.DeviceName));
    }

    /// <summary>Logged Data finds the same channels, colours and device names in both forms.</summary>
    [Fact]
    public void Logged_Data_shows_the_same_channels_for_both_forms()
    {
        StoreBothForms();
        var repository = new SessionDataRepository(_contexts, new RecordingAppLogger());

        var earlier = repository.LoadInitialSession(EarlierForm);
        var current = repository.LoadInitialSession(NewForm);

        Assert.Equal(4, earlier.Channels.Count);
        Assert.Equal(earlier.Channels, current.Channels);
        Assert.Equal(earlier.TotalSampleCount, current.TotalSampleCount);
        Assert.Equal(earlier.Points.Keys.Order(), current.Points.Keys.Order());
        foreach (var key in earlier.Points.Keys)
        {
            Assert.Equal(earlier.Points[key], current.Points[key]);
        }
    }

    /// <summary>
    /// The CSV export of both forms is the same, byte for byte: the same columns in the same order
    /// (device name first, as before), the same device labels in the headers, and the same values.
    /// </summary>
    [Fact]
    public async Task The_CSV_export_is_the_same_for_both_forms()
    {
        StoreBothForms();

        var earlier = await ExportAsync(EarlierForm);
        var current = await ExportAsync(NewForm);

        Assert.Equal(earlier, current);
        var header = earlier.Split('\n')[0];
        var first = header.IndexOf(FirstName, StringComparison.Ordinal);
        Assert.True(first > 0 && first < header.IndexOf(SecondName, StringComparison.Ordinal), header);
    }

    /// <summary>
    /// A new-form session whose device row is missing (its write failed at the session start) still
    /// opens: its channels are drawn grey and labelled by the serial. The values are all there.
    /// </summary>
    [Fact]
    public void A_new_form_session_with_no_device_row_still_opens()
    {
        StoreBothForms();
        using (var context = _contexts.CreateDbContext())
        {
            context.SessionDeviceMetadata.Where(m => m.LoggingSessionID == NewForm).ExecuteDelete();
        }

        var load = new SessionDataRepository(_contexts, new RecordingAppLogger()).LoadInitialSession(NewForm);

        Assert.Equal(4, load.Channels.Count);
        Assert.Equal(12, load.TotalSampleCount);
        Assert.All(load.Channels, c => Assert.Equal(
            OxyPlot.OxyColor.Parse(ChannelSeriesColor.FALLBACK_CHANNEL_COLOR), ChannelSeriesColor.ParseOrFallback(c.Color)));
    }

    /// <summary>
    /// The colour in the channel list reads back, and a list written before it existed reads as
    /// no colour, so such a session keeps the colour its rows store.
    /// </summary>
    [Fact]
    public void The_channel_list_keeps_the_colour_and_reads_an_earlier_list_without_one()
    {
        var current = new SessionDeviceMetadata
        {
            Channels = SessionDeviceMetadata.SerializeChannels([new RecordedChannel("AI0", "AI0", false, "#ffd32f2f")])
        };
        var earlier = new SessionDeviceMetadata
        {
            Channels = """{"Version":2,"Channels":[{"Name":"AI0","Input":"AI0","Scaled":false}]}"""
        };

        Assert.Equal("#ffd32f2f", Assert.Single(current.ReadChannels()).Color);
        Assert.Null(Assert.Single(earlier.ReadChannels()).Color);
        Assert.True(earlier.ListsEveryDevice());
    }

    /// <summary>
    /// The same recording, two devices with two channels each over three timestamps, in both forms.
    /// </summary>
    private void StoreBothForms()
    {
        var devices = new[] { (FirstName, FirstSerial, "#ffd32f2f"), (SecondName, SecondSerial, "#ff1976d2") };
        using (var context = _contexts.CreateDbContext())
        {
            foreach (var id in new[] { EarlierForm, NewForm })
            {
                context.Sessions.Add(new LoggingSession
                {
                    ID = id,
                    Name = $"Session {id}",
                    SessionStart = Start,
                    DeviceMetadata = devices.Select(d => new SessionDeviceMetadata
                    {
                        DeviceSerialNo = d.Item2,
                        DeviceName = d.Item1,
                        SamplingFrequencyHz = 1000,
                        Channels = SessionDeviceMetadata.SerializeChannels(
                            new[] { "AI0", "AI1" }.Select(c => new RecordedChannel(c, c, false, d.Item3))),
                    }).ToList(),
                });
            }

            context.SaveChanges();
            context.Samples.AddRange(Samples(EarlierForm, devices));
            context.SaveChanges();
        }

        using var writer = new SessionSampleWriter(_contexts, new RecordingAppLogger());
        foreach (var sample in Samples(NewForm, devices))
        {
            writer.Add(sample);
        }

        Assert.True(writer.WaitForIdle(TimeSpan.FromSeconds(30)));
    }

    private static IEnumerable<DataSample> Samples(int sessionId, (string Name, string Serial, string Color)[] devices)
    {
        for (var t = 0; t < 3; t++)
        {
            foreach (var (name, serial, color) in devices)
            {
                foreach (var channel in new[] { "AI0", "AI1" })
                {
                    yield return new DataSample
                    {
                        LoggingSessionID = sessionId,
                        DeviceName = name,
                        DeviceSerialNo = serial,
                        ChannelName = channel,
                        Color = color,
                        Type = ChannelType.Analog,
                        TimestampTicks = Start.Ticks + t * TimeSpan.TicksPerMillisecond,
                        Value = t + (channel == "AI1" ? 0.5 : 0) + (serial == FirstSerial ? 10 : 20),
                    };
                }
            }
        }
    }

    /// <summary>Exports a session the way <see cref="OptimizedLoggingSessionExporter"/> does, with its headers.</summary>
    private async Task<string> ExportAsync(int sessionId)
    {
        var source = new LoggingSessionSampleSource(new LoggingSession { ID = sessionId }, _contexts);
        using var buffer = new MemoryStream();
        await using (var writer = new StreamWriter(buffer, new UTF8Encoding(false), leaveOpen: true))
        {
            await new CsvExporter().ExportAsync(source, writer, new CsvExportOptions
            {
                Delimiter = ',',
                TimeZone = TimeZoneInfo.Utc,
                ColumnHeader = CsvColumnHeaders.For(source.Channels, source.LoadDeviceMetadata(), source.ValueUnit),
            }, null, CancellationToken.None);
        }

        return Encoding.UTF8.GetString(buffer.ToArray()).Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}
