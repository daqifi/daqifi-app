using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Exporter;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Issue #1424: an import stored no name for the board, so Logged Data showed "Nyquist 1 014E" where
/// a recording from the same board showed "Kiln rig".
/// </summary>
public sealed class SdCardImportDeviceLabelTests : IDisposable
{
    private const string FileName = "log_20261221_101500.bin";
    private const string Serial = "334"; // the serial SdCardCsvExportTests.WriteLog states

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "daqifi-avalonia-tests", "sd-label-1424-" + Guid.NewGuid().ToString("N"));

    private readonly RecordingAppLogger _log = new();
    private readonly SdCardLogChannelStore _store;

    public SdCardImportDeviceLabelTests()
    {
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(DatabasePath), DatabasePath);
        _store = new SdCardLogChannelStore(Path.Combine(_directory, SdCardLogChannelStore.FILE_NAME));
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    #region From a connected board

    /// <summary>The label a recording stores: the friendly name, or else the type and the serial.</summary>
    [Theory]
    [InlineData("Kiln rig", "Kiln rig")]
    [InlineData("", "Nyquist 1 014E")]
    public async Task An_import_from_a_board_stores_the_label_a_recording_stores(string friendlyName, string expected)
    {
        var device = Board(friendlyName);

        var result = await Importer().ImportFromDeviceAsync(device, FileName);

        Assert.Equal(expected, device.ShortLabel);
        Assert.Equal(expected, RowOf(result.Session.ID).DeviceLabel);
        // The object that goes to the session list, too.
        Assert.Equal(expected, Assert.Single(result.Session.DeviceMetadata).ShownLabel);
        // And the log it came from, so that a complete import can replace an incomplete one (#1209).
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        var stored = context.Sessions.AsNoTracking().Single(s => s.ID == result.Session.ID);
        Assert.Equal((Serial, FileName), (stored.SourceDeviceSerial, stored.SourceLogPath));
    }

    /// <summary>A disconnect during the download can take the name from the device object.</summary>
    [Fact]
    public async Task The_label_is_read_before_the_download()
    {
        var device = Board("Kiln rig");
        var download = device.OnDownload!;
        device.OnDownload = (name, ct) =>
        {
            device.FriendlyName = string.Empty;
            return download(name, ct);
        };

        var result = await Importer().ImportFromDeviceAsync(device, FileName);

        Assert.Equal("Kiln rig", RowOf(result.Session.ID).DeviceLabel);
    }

    /// <summary>
    /// A log with a scaled channel writes its device row with the first batch, so an import that stops
    /// later has the label too.
    /// </summary>
    [Fact]
    public async Task The_row_of_the_first_batch_has_the_label()
    {
        _store.Record(Serial, FileName, new SdCardLogChannels([0], [], new Dictionary<int, string> { [0] = "x * 2" }));
        string? atFirstBatch = null;

        await Importer().ImportFromDeviceAsync(
            Board("Kiln rig", timePoints: SdCardSessionImporter.BatchSize + 1), FileName, new InlineProgress(report =>
            {
                if (report.SamplesProcessed == SdCardSessionImporter.BatchSize)
                {
                    atFirstBatch = RowOf(sessionId: null).DeviceLabel;
                }
            }));

        Assert.Equal("Kiln rig", atFirstBatch);
    }

    #endregion

    #region From a file on the disk

    [Fact]
    public async Task A_file_of_a_connected_board_gets_the_label_of_that_board()
    {
        Stored(1, Serial, "Old name");

        var result = await ImportFile(LogFile(), new RecordingStreamingDevice("335") { FriendlyName = "Pump" }, Board("Kiln rig"));

        Assert.Equal("Kiln rig", RowOf(result.Session.ID).DeviceLabel);
    }

    /// <summary>The board is not there: the newest session of the same serial that has a label names it.</summary>
    [Fact]
    public async Task A_file_of_an_absent_board_gets_the_newest_stored_label_of_that_serial()
    {
        Stored(1, Serial, "Old name");
        Stored(2, Serial, "Kiln rig");
        Stored(3, Serial, null);
        Stored(4, Serial, "");
        Stored(5, "335", "Pump");

        var result = await ImportFile(LogFile(), new RecordingStreamingDevice("335") { FriendlyName = "Pump" });

        Assert.Equal("Kiln rig", RowOf(result.Session.ID).DeviceLabel);
    }

    [Fact]
    public async Task A_file_of_an_unknown_board_stores_no_label()
    {
        Stored(1, "335", "Pump");

        var result = await ImportFile(LogFile(), new RecordingStreamingDevice("335") { FriendlyName = "Pump" });

        var row = RowOf(result.Session.ID);
        Assert.Null(row.DeviceLabel);
        Assert.Equal("Nyquist 1 014E", row.ShownLabel);
    }

    /// <summary>
    /// A file that states no serial can be of any board, also when one with no serial is there. The word
    /// that is stored for the serial does not show (#1431).
    /// </summary>
    [Fact]
    public async Task A_file_with_no_serial_stores_no_label()
    {
        Stored(1, "Unknown", "Pump");
        Stored(2, "", "Pump");

        var result = await ImportFile(LogFile(withSerial: false), new RecordingStreamingDevice("") { FriendlyName = "Pump" });

        Assert.Equal(1, result.SamplesImported);
        AssertNoSerialAndNoLabel(result);
    }

    /// <summary>"Unknown" is what an import stores for no serial, so it is no board, also when a file says it.</summary>
    [Fact]
    public async Task A_file_whose_serial_is_the_word_Unknown_is_a_file_with_no_serial()
    {
        Stored(1, "Unknown", "Pump");
        var path = Path.Combine(_directory, "log_20261221_101500.csv");
        File.WriteAllText(path,
            "# Device: Nyquist 1\n# Serial Number: Unknown\n# Timestamp Tick Rate: 50000000 Hz\nain0_ts,ain0_val\n1000,100\n");

        var result = await ImportFile(path);

        AssertNoSerialAndNoLabel(result);
    }

    private void AssertNoSerialAndNoLabel(SdCardImportResult result)
    {
        var row = RowOf(result.Session.ID);
        Assert.Equal(DeviceSerials.NotStated, row.DeviceSerialNo);
        Assert.Null(row.DeviceLabel);
        Assert.Equal("Nyquist 1", row.ShownLabel);
        Assert.Null(new DeviceLegendGroup(row.DeviceSerialNo, row.ShownLabel).SerialDisplay);
    }

    #endregion

    #region Helpers

    private static RecordingStreamingDevice Board(string friendlyName, int timePoints = 3) => new(Serial)
    {
        FriendlyName = friendlyName,
        DeviceType = DeviceType.Nyquist1,
        SdCardConfiguration = new SdCardDeviceConfiguration
        {
            AnalogPortCount = 16,
            DigitalPortCount = 16,
            TimestampFrequencyHz = 42_000_000,
            DeviceSerialNumber = Serial,
            DevicePartNumber = "Nq1",
            FirmwareVersion = "3.9.1",
            CalibrationValues = Enumerable.Repeat((1.0, 0.0), 16).ToArray(),
            FullScaleCount = 4096,
            PortRange = Enumerable.Repeat(10.0, 16).ToArray(),
            InternalScaleM = Enumerable.Repeat(1.0, 16).ToArray(),
        },
        OnDownload = (name, _) => Task.FromResult(SdCardCsvExportTests.Downloaded(
            name, SdCardCsvExportTests.WriteLog(SdCardCsvExportTests.TempLogPath(), analogPerEntry: 1, timePoints))),
    };

    private string LogFile(bool withSerial = true)
    {
        var path = Path.Combine(_directory, FileName);
        if (withSerial)
        {
            return SdCardCsvExportTests.WriteLog(path, analogPerEntry: 1);
        }

        using var stream = File.Create(path);
        new DaqifiOutMessage { TimestampFreq = 42_000_000, AnalogInPortNum = 16, DevicePn = "Nq1" }.WriteDelimitedTo(stream);
        new DaqifiOutMessage { MsgTimeStamp = 420_000, AnalogInData = { 1000 } }.WriteDelimitedTo(stream);
        return path;
    }

    private Task<SdCardImportResult> ImportFile(string path, params RecordingStreamingDevice[] connected) =>
        Importer().ImportFromFileAsync(path, connectedDevices: connected);

    /// <summary>A session that is in the database before the import.</summary>
    private void Stored(int id, string serial, string? label)
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        context.Sessions.Add(new LoggingSession(id, $"Session {id}")
        {
            // The oldest log last: the session ID says when a label was stored, the start does not.
            SessionStart = new DateTime(2026, 12, 1).AddDays(-id),
            DeviceMetadata = [new SessionDeviceMetadata { DeviceSerialNo = serial, DeviceName = "Nq1", DeviceLabel = label }],
        });
        context.SaveChanges();
    }

    private SessionDeviceMetadata RowOf(int? sessionId)
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        return Assert.Single(context.SessionDeviceMetadata.AsNoTracking()
            .Where(m => sessionId == null || m.LoggingSessionID == sessionId));
    }

    private SdCardSessionImporter Importer() =>
        new(TestDatabase.Contexts(DatabasePath), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, _log, _store);

    private sealed class InlineProgress(Action<ImportProgress> onReport) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => onReport(value);
    }

    #endregion
}
