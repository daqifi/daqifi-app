using System.Globalization;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.ViewModels;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Exporter;

/// <summary>
/// Issue #334: an SD card log can be written straight to CSV, with no session in the app.
///
/// <para>
/// The CSV must be the file an import of the log and an export of that session give: the same
/// channel names (#777, #792), units (#801) and header row (#805). These compare the two files
/// line for line, for the cases where the import's naming differs from the log's positions.
/// </para>
/// </summary>
public sealed class SdCardCsvExportTests : IDisposable
{
    private const string FileName = "log_20261207_101500.bin";
    private const ulong SerialNumber = 334;
    private const string Serial = "334";
    private const int TimePoints = 12;

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "daqifi-avalonia-tests", "sd-csv-334-" + Guid.NewGuid().ToString("N"));

    private readonly RecordingAppLogger _log = new();
    private readonly SdCardLogChannelStore _store;

    public SdCardCsvExportTests()
    {
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(Factory(), DatabasePath);
        _store = new SdCardLogChannelStore(Path.Combine(_directory, SdCardLogChannelStore.FILE_NAME));
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    /// <summary>The cases where an import does not name a value by its position, or not in volts.</summary>
    public enum Case
    {
        /// <summary>The record says AI5: the one value is AI5, not AI0.</summary>
        Ai5Recorded,

        /// <summary>The record says AI2 and AI7.</summary>
        TwoChannelsRecorded,

        /// <summary>No record: named by position, and the session name says so.</summary>
        NoRecord,

        /// <summary>The device states no full-scale count: raw counts, labelled so.</summary>
        RawCounts,

        /// <summary>The record says AI0 with the scale x * 10 + 5, and AI1 with none (#1345).</summary>
        Ai0Scaled,
    }

    /// <summary>
    /// The headline fact: the direct CSV is byte for byte the CSV of import + export, for every case
    /// where the import's names or units are not Core's.
    /// </summary>
    [Theory]
    [InlineData(Case.Ai5Recorded)]
    [InlineData(Case.TwoChannelsRecorded)]
    [InlineData(Case.NoRecord)]
    [InlineData(Case.RawCounts)]
    [InlineData(Case.Ai0Scaled)]
    public async Task The_CSV_is_the_one_an_import_and_export_give(Case @case)
    {
        var device = DeviceFor(@case);

        var direct = Path.Combine(_directory, "direct.csv");
        var result = await Exporter().ExportAsync(device, FileName, direct, null, CancellationToken.None);

        var imported = await Importer().ImportFromDeviceAsync(device, FileName);
        var viaImport = await ExportThroughTheDialog(imported.Session.ID);

        Assert.True(result.SessionPersisted);
        Assert.Equal(imported.SamplesImported, result.SamplesImported);
        Assert.Equal(viaImport, File.ReadLines(direct).Where(line => line.Length > 0).ToList());
        Assert.Equal(TimePoints + 1, viaImport.Count);

        // And the case is the one it claims to be, so the equality above is not two equally wrong files.
        var header = viaImport[0];
        Assert.Contains(@case switch
        {
            Case.Ai5Recorded => ",AI5 (V)",
            Case.TwoChannelsRecorded => ",AI2 (V),AI7 (V)",
            Case.NoRecord => ",AI0 (V),AI1 (V)",
            Case.Ai0Scaled => ",AI0,AI1 (V)",
            _ => ",AI5 (raw counts)",
        }, header);

        if (@case == Case.Ai0Scaled)
        {
            // The first entry is 1000 and 1001 of 4096 counts at 10 V; AI1 has a 0.01 V offset.
            var cells = viaImport[1].Split(',').TakeLast(2).Select(c => double.Parse(c, CultureInfo.InvariantCulture)).ToArray();
            Assert.Equal(1000 / 4096.0 * 10 * 10 + 5, cells[0], precision: 6);
            Assert.Equal(1001 / 4096.0 * 10 + 0.01, cells[1], precision: 6);
        }
    }

    /// <summary>
    /// The columns have the names of the recording, with the input, as the CSV of a recording to the
    /// app. A comma, a quote, a semicolon and a line break in a name stay inside its cell.
    /// </summary>
    [Fact]
    public async Task The_CSV_has_the_names_of_the_recording()
    {
        var device = DeviceFor(Case.NoRecord);
        _store.Record(Serial, FileName, new SdCardLogChannels([0, 1], [], new Dictionary<int, string>(),
            new Dictionary<string, string> { ["AI0"] = "Motor, \"temp\"; A\nB", ["AI1"] = "Temp (AI1)" }));

        var direct = Path.Combine(_directory, "direct.csv");
        await Exporter().ExportAsync(device, FileName, direct, null, CancellationToken.None);
        var imported = await Importer().ImportFromDeviceAsync(device, FileName);
        var viaImport = await ExportThroughTheDialog(imported.Session.ID);

        Assert.Contains(",\"Motor, \"\"temp\"\"; A\nB [AI0] (V)\",Temp (AI1) (V)", await File.ReadAllTextAsync(direct));
        Assert.Equal(viaImport, File.ReadLines(direct).Where(line => line.Length > 0).ToList());
    }

    /// <summary>The export's private database is gone afterwards.</summary>
    [Fact]
    public async Task The_export_leaves_no_temporary_folder()
    {
        var path = Path.Combine(_directory, "out.csv");

        await Exporter().ExportAsync(DeviceFor(Case.Ai5Recorded), FileName, path, null, CancellationToken.None);

        Assert.True(File.Exists(path));
        Assert.Empty(TemporaryFolders());
    }

    /// <summary>
    /// A download that fails reaches the caller unchanged, for the classifier, and writes no file.
    /// </summary>
    [Fact]
    public async Task A_failed_download_throws_and_writes_nothing()
    {
        var device = DeviceFor(Case.Ai5Recorded);
        device.OnDownload = (name, _) => throw new SdCardTransferStalledException(
            name, 0, SdCardTransferStallReason.TransportClosed, null, null);
        var path = Path.Combine(_directory, "failed.csv");

        await Assert.ThrowsAsync<SdCardTransferStalledException>(() =>
            Exporter().ExportAsync(device, FileName, path, null, CancellationToken.None));

        Assert.False(File.Exists(path));
        Assert.Empty(TemporaryFolders());
    }

    /// <summary>A log with no samples writes no file, and says so through the import's result.</summary>
    [Fact]
    public async Task An_empty_log_writes_no_file()
    {
        var device = DeviceFor(Case.Ai5Recorded);
        device.OnDownload = (name, _) => Task.FromResult(Downloaded(name, WriteLog(TempLogPath(), analogPerEntry: 1, timePoints: 0)));
        var path = Path.Combine(_directory, "empty.csv");

        var result = await Exporter().ExportAsync(device, FileName, path, null, CancellationToken.None);

        Assert.False(result.SessionPersisted);
        Assert.False(File.Exists(path));
    }

    /// <summary>
    /// A log whose every reading is NaN holds readings, not nothing: the result says how many were
    /// left out, so the pane does not call it empty (review of PR #939). No file is written.
    /// </summary>
    [Fact]
    public async Task A_log_of_NaN_readings_writes_no_file_and_says_why()
    {
        var device = DeviceFor(Case.Ai5Recorded);
        device.OnDownload = (name, _) => Task.FromResult(Downloaded(name, WriteLog(TempLogPath(), analogPerEntry: 1, nan: true)));
        var path = Path.Combine(_directory, "nan.csv");

        var result = await Exporter().ExportAsync(device, FileName, path, null, CancellationToken.None);

        Assert.False(result.SessionPersisted);
        Assert.Equal(0, result.SamplesImported);
        Assert.Equal(TimePoints, result.ReadingsDropped);
        Assert.False(File.Exists(path));
        Assert.Equal(
            $"Every reading in {FileName} was NaN (it had no numeric value), so no CSV was written.",
            DeviceLogsViewModel.DescribeCsvExport(FileName, "nan.csv", written: false, result).Message);
    }

    #region Helpers

    private RecordingStreamingDevice DeviceFor(Case @case)
    {
        var analogPerEntry = @case is Case.TwoChannelsRecorded or Case.NoRecord or Case.Ai0Scaled ? 2 : 1;
        switch (@case)
        {
            case Case.Ai5Recorded:
            case Case.RawCounts:
                _store.Record(Serial, FileName, new SdCardLogChannels([5], []));
                break;
            case Case.TwoChannelsRecorded:
                _store.Record(Serial, FileName, new SdCardLogChannels([2, 7], []));
                break;
            case Case.Ai0Scaled:
                _store.Record(Serial, FileName, new SdCardLogChannels([0, 1], [], new Dictionary<int, string> { [0] = "x * 10 + 5" }));
                break;
        }

        return new RecordingStreamingDevice(Serial)
        {
            SdCardConfiguration = new SdCardDeviceConfiguration
            {
                AnalogPortCount = 16,
                DigitalPortCount = 16,
                TimestampFrequencyHz = 42_000_000,
                DeviceSerialNumber = Serial,
                DevicePartNumber = "Nq1",
                FirmwareVersion = "3.9.1",
                CalibrationValues = Enumerable.Range(0, 16).Select(n => (1.0, n * 0.01)).ToArray(),
                FullScaleCount = @case == Case.RawCounts ? 0u : 4096u,
                PortRange = Enumerable.Repeat(10.0, 16).ToArray(),
                InternalScaleM = Enumerable.Repeat(1.0, 16).ToArray(),
            },
            // A new file per download: the import deletes the file it downloaded.
            OnDownload = (name, _) => Task.FromResult(Downloaded(name, WriteLog(TempLogPath(), analogPerEntry))),
        };
    }

    /// <summary>
    /// A protobuf log as firmware 3.9.1 writes it: the sd_metadata frame stating this test's serial,
    /// then entries of <paramref name="analogPerEntry"/> raw values 42 MHz ticks apart. With
    /// <paramref name="nan"/>, each value is a NaN on the float leg instead.
    /// </summary>
    internal static string WriteLog(string path, int analogPerEntry, int timePoints = TimePoints, bool nan = false)
    {
        using var stream = File.Create(path);
        new DaqifiOutMessage
        {
            TimestampFreq = 42_000_000,
            AnalogInPortNum = 16,
            DigitalPortNum = 16,
            DeviceSn = SerialNumber,
            DevicePn = "Nq1",
            DeviceFwRev = "3.9.1",
        }.WriteDelimitedTo(stream);

        for (var i = 0; i < timePoints; i++)
        {
            var message = new DaqifiOutMessage { MsgTimeStamp = (uint)((i + 1) * 420_000) };
            for (var k = 0; k < analogPerEntry; k++)
            {
                if (nan)
                {
                    message.AnalogInDataFloat.Add(float.NaN);
                }
                else
                {
                    message.AnalogInData.Add(1000 + 100 * i + k);
                }
            }

            message.WriteDelimitedTo(stream);
        }

        return path;
    }

    internal static string TempLogPath() =>
        Path.Combine(Path.GetTempPath(), "daqifi-334-" + Guid.NewGuid().ToString("N") + ".bin");

    internal static SdCardDownloadResult Downloaded(string name, string path) =>
        new() { FileName = name, SizeInBytes = new FileInfo(path).Length, Duration = TimeSpan.Zero, FilePath = path };

    private string[] TemporaryFolders() =>
        Directory.GetDirectories(_directory, SdCardCsvExporter.WorkFolderPrefix + "*");

    /// <summary>The lines of the CSV the Export dialog writes for the saved session, as in the app.</summary>
    private async Task<List<string>> ExportThroughTheDialog(int sessionId)
    {
        var path = Path.Combine(_directory, $"export-{sessionId}-{Guid.NewGuid():N}.csv");
        var dialog = new ExportDialogViewModel(Factory(), sessionId) { ExportFilePath = path };

        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.True(dialog.ExportSucceeded, dialog.ExportResultMessage);
        return File.ReadLines(path).Where(line => line.Length > 0).ToList();
    }

    private SdCardCsvExporter Exporter() => new(_log, _store, workRoot: _directory);

    private SdCardSessionImporter Importer() =>
        new(Factory(), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, _log, _store);

    private IDbContextFactory<LoggingContext> Factory() => TestDatabase.Contexts(DatabasePath);

    #endregion
}
