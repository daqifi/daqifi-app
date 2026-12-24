using Daqifi.Core.Export;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Exporter;

/// <summary>
/// The header row of a CSV export (issue #805): readable names with the input and the unit, and the
/// device only when there are two or more. Core writes them through
/// <see cref="CsvExportOptions.ColumnHeader"/>. Before the fix every column was headed
/// <c>Nq1:9090539562006014104:AI0</c>.
/// </summary>
public sealed class CsvColumnHeadersTests : IDisposable
{
    /// <summary>0xE898, so the label of a device with this serial ends in "E898".</summary>
    private const string SerialE898 = "59544";

    /// <summary>0x1234.</summary>
    private const string Serial1234 = "4660";

    private static readonly TimeZoneInfo UtcMinus7 =
        TimeZoneInfo.CreateCustomTimeZone("test-7", TimeSpan.FromHours(-7), "UTC-7", "UTC-7");

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "daqifi-csv-headers-" + Guid.NewGuid().ToString("N"));

    public CsvColumnHeadersTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    [Fact]
    public void A_single_device_session_is_headed_by_channel_and_unit_with_no_device()
    {
        var headers = CsvColumnHeaders.Channels(
            [Analog("Nq1", SerialE898, "AI0"), Analog("Nq1", SerialE898, "AI1")], [], analogUnit: null);

        Assert.Equal(["AI0 (V)", "AI1 (V)"], headers);
    }

    [Fact]
    public void A_two_device_session_puts_the_short_device_label_in_front()
    {
        var headers = CsvColumnHeaders.Channels(
            [Analog("Nq1", SerialE898, "AI0"), Analog("Nq2", Serial1234, "AI0")], [], analogUnit: null);

        Assert.Equal(["Nyquist 1 E898 · AI0 (V)", "Nyquist 2 1234 · AI0 (V)"], headers);
    }

    /// <summary>#816: the file names a renamed board as Logged Data does.</summary>
    [Fact]
    public void A_renamed_device_has_its_name_in_front()
    {
        var headers = CsvColumnHeaders.Channels(
            [Analog("", SerialE898, "AI0"), Analog("", Serial1234, "AI0")],
            [
                new SessionDeviceMetadata { DeviceSerialNo = SerialE898, DeviceName = "Nq1", DeviceLabel = "Kiln rig" },
                new SessionDeviceMetadata { DeviceSerialNo = Serial1234, DeviceName = "Nq2" },
            ],
            analogUnit: null);

        Assert.Equal(["Kiln rig · AI0 (V)", "Nyquist 2 1234 · AI0 (V)"], headers);
    }

    [Fact]
    public void Two_devices_with_the_same_short_label_get_their_full_serial()
    {
        // 0x1E898 and 0xE898 share the last four hex characters.
        var headers = CsvColumnHeaders.Channels(
            [Analog("Nq1", "125080", "AI0"), Analog("Nq1", SerialE898, "AI0")], [], analogUnit: null);

        Assert.Equal(
            ["Nyquist 1 E898 (000000000001E898) · AI0 (V)", "Nyquist 1 E898 (000000000000E898) · AI0 (V)"],
            headers);
    }

    [Fact]
    public void A_renamed_channel_shows_its_name_and_its_input()
    {
        var headers = CsvColumnHeaders.Channels(
            [Analog("Nq1", SerialE898, "AI0"), Analog("Nq1", SerialE898, "Light sensor")],
            [Metadata(SerialE898, new("AI0", "AI0", false), new("Light sensor", "AI5", false))], analogUnit: null);

        Assert.Equal(["AI0 (V)", "Light sensor [AI5] (V)"], headers);
    }

    /// <summary>
    /// Issue #1003: the session lists the device's channels and this name is not in the list, so the
    /// app does not know whether its values are volts. A scaled channel read "(V)" here. A device with
    /// no list (an older session) still reads volts.
    /// </summary>
    [Fact]
    public void A_channel_that_the_session_list_does_not_name_has_no_unit()
    {
        var headers = CsvColumnHeaders.Channels(
            [Analog("Nq1", SerialE898, "AI0"), Analog("Nq1", SerialE898, "Probe B"), Analog("Nq2", Serial1234, "AI0")],
            [Metadata(SerialE898, new("AI0", "AI0", false), new("Probe A", "AI1", true))], analogUnit: null);

        Assert.Equal(["Nyquist 1 E898 · AI0 (V)", "Nyquist 1 E898 · Probe B", "Nyquist 2 1234 · AI0 (V)"], headers);
    }

    [Fact]
    public void A_renamed_channel_of_an_older_session_shows_its_name_only()
    {
        // No metadata: recorded before the input was stored, or imported.
        var headers = CsvColumnHeaders.Channels([Analog("Nq1", SerialE898, "Light sensor")], [], analogUnit: null);

        Assert.Equal(["Light sensor (V)"], headers);
    }

    /// <summary>
    /// A source that states its analog unit (raw ADC counts from an uncalibrated SD import, #801)
    /// keeps it: a count must never be headed as a volt. Digital and user-scaled columns do not take it.
    /// </summary>
    [Fact]
    public void The_source_analog_unit_replaces_volts()
    {
        var headers = CsvColumnHeaders.Channels(
            [Analog("Nq1", SerialE898, "AI0"), Analog("Nq1", SerialE898, "Temp"),
             new ChannelDescriptor("Nq1", SerialE898, "DIO0", ChannelType.Digital)],
            [Metadata(SerialE898, new RecordedChannel("AI0", "AI0", Scaled: false), new RecordedChannel("Temp", "AI3", Scaled: true))],
            analogUnit: "raw counts");

        Assert.Equal(["AI0 (raw counts)", "Temp [AI3]", "DIO0 (0/1)"], headers);
    }

    [Fact]
    public void A_digital_channel_is_headed_0_1()
    {
        var headers = CsvColumnHeaders.Channels(
            [new ChannelDescriptor("Nq1", SerialE898, "DIO0", ChannelType.Digital)],
            [Metadata(SerialE898, new RecordedChannel("DIO0", "DIO0", false))], analogUnit: null);

        Assert.Equal(["DIO0 (0/1)"], headers);
    }

    [Fact]
    public void A_scaled_channel_claims_no_unit()
    {
        var headers = CsvColumnHeaders.Channels(
            [Analog("Nq1", SerialE898, "Temp")],
            [Metadata(SerialE898, new RecordedChannel("Temp", "AI3", Scaled: true))], analogUnit: null);

        Assert.Equal(["Temp [AI3]"], headers);
    }

    [Fact]
    public void A_duplicate_name_that_already_carries_its_input_does_not_repeat_it()
    {
        var headers = CsvColumnHeaders.Channels(
            [Analog("Nq1", SerialE898, "Temp (AI3)")],
            [Metadata(SerialE898, new RecordedChannel("Temp (AI3)", "AI3", false))], analogUnit: null);

        Assert.Equal(["Temp (AI3) (V)"], headers);
    }

    [Fact]
    public void Metadata_of_another_device_does_not_label_a_channel()
    {
        var headers = CsvColumnHeaders.Channels(
            [Analog("Nq1", SerialE898, "Light sensor")],
            [Metadata(Serial1234, new RecordedChannel("Light sensor", "AI5", true))], analogUnit: null);

        Assert.Equal(["Light sensor (V)"], headers);
    }

    /// <summary>
    /// The function Core asks for each column's header: it finds the readable header by the
    /// channel's key, and a channel it was not made for gets Core's own header (null).
    /// </summary>
    [Fact]
    public void The_column_header_function_finds_each_header_by_the_channel_key()
    {
        var first = Analog("Nq1", SerialE898, "AI0");
        var second = Analog("Nq2", Serial1234, "AI0");
        var header = CsvColumnHeaders.For([first, second], [], analogUnit: null);

        Assert.Equal("Nyquist 1 E898 · AI0 (V)", header(first, "V"));
        Assert.Equal("Nyquist 2 1234 · AI0 (V)", header(new ChannelDescriptor("Nq2", Serial1234, "AI0", ChannelType.Analog), null));
        Assert.Null(header(Analog("Nq1", SerialE898, "AI1"), null));
    }

    /// <summary>
    /// Core writes the headers the function gives, escaped as it escapes its own: a header that
    /// holds the delimiter is quoted, and one that starts like a formula gets a <c>'</c>.
    /// </summary>
    [Fact]
    public async Task Core_writes_and_escapes_the_readable_headers()
    {
        var channels = new List<ChannelDescriptor> { Analog("Nq1", SerialE898, "a,b"), Analog("Nq1", SerialE898, "=SUM(A1)") };
        var core = new StringWriter();

        await new CsvExporter().ExportAsync(new HeaderOnlySource(channels), core, new CsvExportOptions
        {
            ColumnHeader = CsvColumnHeaders.For(channels, [], analogUnit: null),
        });

        Assert.Equal("Time,\"a,b (V)\",'=SUM(A1) (V)" + Environment.NewLine, core.ToString());
    }

    /// <summary>
    /// PR #1395 review: Core writes "@Rig" as "'@Rig", which can also be the name of the other device.
    /// The file must still tell the two apart, or the import puts the readings of both under one device.
    /// </summary>
    [Theory]
    [InlineData("Kiln rig", "Kiln rig", "Kiln rig (E898)", "Kiln rig (1234)")]
    [InlineData("@Rig", "'@Rig", "@Rig (E898)", "@Rig (1234)")]
    [InlineData("=1+1", "'=1+1", "=1+1 (E898)", "=1+1 (1234)")]
    [InlineData("@Rig", "@Oven", "@Rig", "@Oven")]
    [InlineData("Lab · Kiln", "Lab · Pump", "Lab · Kiln", "Lab · Pump")]
    [InlineData("Lab · Kiln", "Pump", "Lab · Kiln", "Pump")]
    [InlineData("Lab · Kiln", "Lab\u00A0·\u00A0Kiln", "Lab · Kiln", "Lab\u00A0·\u00A0Kiln")]
    [InlineData("Lab · Kiln", "Lab \u2060· Kiln", "Lab · Kiln", "Lab \u2060· Kiln")]
    [InlineData("Lab · · Kiln", "Lab ·", "Lab · · Kiln", "Lab ·")]
    public async Task Two_devices_stay_two_devices_through_the_file(string first, string second, string firstRead, string secondRead)
    {
        var channels = new List<ChannelDescriptor> { Analog("", SerialE898, "AI0"), Analog("", Serial1234, "AI0") };
        SessionDeviceMetadata[] metadata =
        [
            new() { DeviceSerialNo = SerialE898, DeviceName = "Nq1", DeviceLabel = first },
            new() { DeviceSerialNo = Serial1234, DeviceName = "Nq1", DeviceLabel = second },
        ];
        var core = new StringWriter();

        await new CsvExporter().ExportAsync(new HeaderOnlySource(channels), core, new CsvExportOptions
        {
            ColumnHeader = CsvColumnHeaders.For(channels, metadata, analogUnit: null),
        });

        var file = CsvExportFile.FromHeader(core.ToString().Split(Environment.NewLine)[0]);
        Assert.NotNull(file);
        Assert.Equal([firstRead, secondRead], file.Columns.Select(c => c.Device));
        Assert.All(file.Columns, c => Assert.Equal("AI0", c.Name));
    }

    [Theory]
    [InlineData("Tank A · Temp")]
    [InlineData("Tank A\u00A0·\u00A0Temp")]
    [InlineData("Tank A \u2060· Temp · In")]
    public void A_channel_name_with_a_dot_stays_as_it_is_in_a_file_of_two_devices(string name)
    {
        var headers = CsvColumnHeaders.Channels([Analog("Nq1", SerialE898, name), Analog("Nq1", Serial1234, name)], [], analogUnit: null);

        var file = CsvExportFile.FromHeader("Time," + string.Join(',', headers));

        Assert.NotNull(file);
        Assert.Equal(2, file.Columns.Select(c => c.Device).Distinct().Count());
        Assert.All(file.Columns, c => Assert.Equal(name, c.Name));
    }

    /// <summary>
    /// PR #1395 review: two boards with one name and one serial tail get the full serial, and the name
    /// of the third board looks like the label of the first one.
    /// </summary>
    [Fact]
    public async Task A_name_that_looks_like_a_made_label_stays_its_own_device_in_the_file()
    {
        (string Serial, string Name)[] boards =
        [
            ("7E2815916200E898", "Rig"), ("7E2815916201E898", "Rig"), ("7E2815916200E899", "Rig (7E2815916200E898)"),
        ];
        var channels = boards.Select(b => Analog("", b.Serial, "AI0")).ToList();
        var metadata = boards
            .Select(b => new SessionDeviceMetadata { DeviceSerialNo = b.Serial, DeviceName = "Nq1", DeviceLabel = b.Name }).ToArray();
        var core = new StringWriter();

        await new CsvExporter().ExportAsync(new HeaderOnlySource(channels), core, new CsvExportOptions
        {
            ColumnHeader = CsvColumnHeaders.For(channels, metadata, analogUnit: null),
        });

        var file = CsvExportFile.FromHeader(core.ToString().Split(Environment.NewLine)[0]);
        Assert.NotNull(file);
        Assert.Equal(3, file.Columns.Select(c => c.Device).Distinct().Count());
        Assert.All(file.Columns, c => Assert.Equal("AI0", c.Name));
    }

    /// <summary>
    /// Through the production exporter and a real database: the stored channel record reaches the
    /// header, the time column keeps Core's header, and each absolute time carries its UTC offset,
    /// so the file still says which zone it uses. The data rows are the ones Core writes, byte for
    /// byte.
    /// </summary>
    [Fact]
    public async Task The_exporter_writes_the_readable_header_over_Cores_data_rows()
    {
        var contexts = TestDatabase.Contexts(Path.Combine(_root, "DAQiFiDatabase.db"));
        var start = new DateTime(2026, 12, 5, 8, 44, 50);
        await using (var context = contexts.CreateDbContext())
        {
            await context.Database.EnsureCreatedAsync();
            context.Sessions.Add(new LoggingSession { ID = 1, Name = "S", SessionStart = start });
            context.SessionDeviceMetadata.Add(Metadata(SerialE898,
                new RecordedChannel("AI0", "AI0", false), new RecordedChannel("Light, sensor", "AI5", false)));
            for (var i = 0; i < 3; i++)
            {
                context.Samples.Add(Sample(start.AddMilliseconds(10 * i), "AI0", ChannelType.Analog, 0.5 + i));
                context.Samples.Add(Sample(start.AddMilliseconds(10 * i), "Light, sensor", ChannelType.Analog, -1.25 * i));
                context.Samples.Add(Sample(start.AddMilliseconds(10 * i), "DIO0", ChannelType.Digital, i % 2));
            }

            await context.SaveChangesAsync();
        }

        var path = Path.Combine(_root, "out.csv");
        var session = new LoggingSession { ID = 1, Name = "S" };
        Assert.True(new OptimizedLoggingSessionExporter(contexts) { LocalZone = UtcMinus7 }.ExportLoggingSession(
            session, path, exportRelativeTime: false, new Progress<int>(), CancellationToken.None, 0, 1));
        var lines = await File.ReadAllLinesAsync(path);

        // The delimiter is the user's setting, which another test can change: read the one this
        // export used from just after the time header, which holds none of the delimiters.
        const string timeHeader = "Time";
        var delimiter = lines[0][timeHeader.Length];
        Assert.Equal(
            string.Join(delimiter,
                timeHeader,
                "AI0 (V)",
                // In its hardware place (#1038): AI5, an analog input, before the digital DIO0,
                // whatever its name.
                CsvExporter.EscapeField("Light, sensor [AI5] (V)", delimiter),
                "DIO0 (0/1)"),
            lines[0]);
        Assert.StartsWith("2026-12-05T08:44:50.0000000-07:00" + delimiter, lines[1], StringComparison.Ordinal);

        // Core's own output from the same rows: only the header row may differ.
        var source = new LoggingSessionSampleSource(session, contexts);
        var core = new StringWriter();
        await new CsvExporter().ExportAsync(source, core, new CsvExportOptions { Delimiter = delimiter, TimeZone = UtcMinus7 });
        var coreLines = core.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("Time", coreLines[0], StringComparison.Ordinal);
        Assert.Contains($"Nq1:{SerialE898}:AI0", coreLines[0], StringComparison.Ordinal);
        Assert.Equal(coreLines[1..], lines[1..]);
        Assert.Equal(4, lines.Length);
    }

    private static ChannelDescriptor Analog(string device, string serial, string channel) =>
        new(device, serial, channel, ChannelType.Analog);

    private static SessionDeviceMetadata Metadata(string serial, params RecordedChannel[] channels) => new()
    {
        LoggingSessionID = 1,
        DeviceSerialNo = serial,
        DeviceName = "Nq1",
        SamplingFrequencyHz = 100,
        Channels = SessionDeviceMetadata.SerializeChannels(channels),
    };

    private static DataSample Sample(DateTime time, string channel, ChannelType type, double value) => new()
    {
        LoggingSessionID = 1,
        DeviceName = "Nq1",
        DeviceSerialNo = SerialE898,
        ChannelName = channel,
        Color = "#FF0288D1",
        Type = type,
        TimestampTicks = time.Ticks,
        Value = value,
    };

    /// <summary>A source with channels and no samples: Core writes the header row only.</summary>
    private sealed class HeaderOnlySource(IReadOnlyList<ChannelDescriptor> channels) : ISampleSource
    {
        public IReadOnlyList<ChannelDescriptor> Channels => channels;

        public string? ValueUnit => null;

        public ValueTask<long?> GetSampleCountAsync(CancellationToken cancellationToken = default) => new(0L);

        public async IAsyncEnumerable<SampleRow> StreamSamplesAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
