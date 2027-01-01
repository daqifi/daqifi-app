using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The board goes on in <c>log_...-1.bin</c> at its size limit and after a write error. The app imported each log on its own,
/// all with the time of the start. Now they are one recording, put together by the clock of the board.
/// </summary>
public sealed class SplitRecordingImportTests : IDisposable
{
    private const string First = "P001/log_20261224_101500.bin";
    private const string Second = "P001/log_20261224_101500-1.bin";
    private const string Third = "P002/log_20261224_101500-2.bin";
    private const string Serial = "777";
    private const uint Hz = 42_000_000;

    // The counter of the board begins again inside of the first log.
    private const uint FirstTick = uint.MaxValue - Hz / 5;
    private static readonly DateTime Start = new(2026, 12, 24, 10, 15, 0);

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "split-recording-" + Guid.NewGuid().ToString("N"));

    private readonly Dictionary<string, byte[]> _card = new()
    {
        [First] = Log(0, 4),
        [Second] = Log(5, 3), // the board lost 4.7 s here
        [Third] = Log(5.3, 2), // and nothing here
    };

    private readonly List<string> _tempFiles = [];
    private readonly RecordingAppLogger _log = new();

    public SplitRecordingImportTests()
    {
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(Contexts(), DatabasePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Fact]
    public async Task The_logs_are_one_session_with_the_time_of_each_reading()
    {
        var bytes = new List<long>();

        var result = await ImportAsync(new Progress(report => { if (report.BytesDownloaded is { } count) { bytes.Add(count); } }), Second, Third);

        Assert.Equal([0, 0.1, 0.2, 0.3, 5, 5.1, 5.2, 5.3, 5.4], Seconds(result.Session.ID));
        Assert.Equal(Start, result.Session.SessionStart);
        Assert.StartsWith("SD Import - log_20261224_101500 ", result.Session.Name + " ", StringComparison.Ordinal);
        Assert.DoesNotContain("part", result.Session.Name, StringComparison.Ordinal);
        Assert.Equal([Second, Third], result.LaterParts);
        Assert.Null(result.LaterPartFailure);
        Assert.False(result.HasIncompleteData);
        Assert.Contains(SdCardImportGuidance.PartsJoined(3), result.OutcomeGuidance, StringComparison.Ordinal);
        Assert.DoesNotContain(SdCardImportGuidance.LaterPartOfARecording, result.OutcomeGuidance, StringComparison.Ordinal);

        // The bar goes up once for all of the logs.
        Assert.Equal(bytes.Order(), bytes);
        Assert.Equal(_card.Values.Sum(log => log.Length), bytes[^1]);

        var start = result.Session.SessionStart;
        Assert.Equal(
            _card.Select(log => (log.Key, start, (long)log.Value.Length)).Order(),
            new ImportedSessionStore(Contexts(), _log).CompleteImportsFrom(Serial).Order());
        Assert.All(_tempFiles, file => Assert.False(File.Exists(file)));
    }

    /// <summary>On a real board (firmware 3.10.0), three of five split recordings had an empty log, two of them as the first one.</summary>
    [Fact]
    public async Task A_recording_with_an_empty_first_log_is_one_session()
    {
        _card[First] = [];

        var result = await ImportAsync(null, Second, Third);

        Assert.Equal([0, 0.1, 0.2, 0.3, 0.4], Seconds(result.Session.ID));
        Assert.Equal(Start, result.Session.SessionStart);
        Assert.StartsWith("SD Import - log_20261224_101500 ", result.Session.Name + " ", StringComparison.Ordinal);
        Assert.Equal([Second, Third], result.LaterParts);
    }

    /// <summary>The cut is inside of the recording and not at its end, and no reading may come from the bytes of two logs.</summary>
    [Fact]
    public async Task A_cut_end_of_the_first_log_is_reported_and_costs_only_its_last_reading()
    {
        _card[First] = _card[First][..^2];

        var result = await ImportAsync(null, Second);

        Assert.Equal([0, 0.1, 0.2, 5, 5.1, 5.2], Seconds(result.Session.ID));
        Assert.True(result.HasIncompleteData);
        var store = new ImportedSessionStore(Contexts(), _log);
        Assert.Empty(store.CompleteImportsFrom(Serial));
        Assert.Equal([First, Second], store.PartialImportsFrom(Serial).Select(log => log.Path).Order(StringComparer.Ordinal).Reverse());
        Assert.Contains("and its later parts", result.Session.PartialImportTooltip, StringComparison.Ordinal);
    }

    /// <summary>A lost board ends the import, as with one log: the user gets the recording with the next try.</summary>
    [Fact]
    public async Task A_board_that_goes_away_during_a_later_log_leaves_nothing()
    {
        var device = Device();
        var download = device.OnDownload!;
        device.OnDownload = (name, ct) =>
        {
            if (name == Second) { device.IsConnected = false; throw new IOException("The port is gone."); }
            return download(name, ct);
        };

        await Assert.ThrowsAnyAsync<Exception>(() => Importer().ImportFromDeviceAsync(device, First, laterParts: [Second]));

        using var context = Contexts().CreateDbContext();
        Assert.Empty(context.Sessions);
        Assert.All(_tempFiles, file => Assert.False(File.Exists(file)));
    }

    [Theory]
    [InlineData("log_20261224_101500.bin", "1,2", "1,2")]
    [InlineData("log_20261224_101500.bin", "2", "")] // one is missing, so the time of the next one is not known
    [InlineData("log_20261224_101500.bin", "1,3", "1")]
    [InlineData("log_20261224_101500.bin", "1,1,2", "")] // two folders with this name
    [InlineData("log_20261224_101500.bin", "1:empty,2", "2")]
    [InlineData("log_20261224_101500-1.bin", "1,2", "")]
    [InlineData("pump.bin", "1", "")] // a name that a user can give
    public void Only_logs_that_follow_each_other_are_joined(string name, string numbers, string expected)
    {
        var recording = name.Replace("-1.bin", ".bin", StringComparison.Ordinal).Replace(".bin", "", StringComparison.Ordinal);
        var picked = new SdCardFile { FileName = name, SizeInBytes = 9 };
        List<SdCardFile> listed = [.. numbers.Split(',').Reverse().Select((number, i) => new SdCardFile
        {
            FileName = $"{recording}-{number[0]}.bin", RelativePath = $"P{i:000}/{recording}-{number[0]}.bin",
            SizeInBytes = number.EndsWith("empty", StringComparison.Ordinal) ? 0 : 9,
        }), new SdCardFile { FileName = recording + ".bin", SizeInBytes = 9 }, new SdCardFile { FileName = $"{recording}-1.csv", SizeInBytes = 9 }];

        var joined = SdCardLogPart.FollowingPartsOf(picked, listed);

        Assert.Equal(
            expected.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(number => $"{recording}-{number}.bin"), joined.Select(file => file.FileName));
    }

    private Task<SdCardImportResult> ImportAsync(IProgress<ImportProgress>? progress, params string[] laterParts) =>
        Importer().ImportFromDeviceAsync(Device(), First, progress, laterParts: laterParts);

    private SdCardSessionImporter Importer() => new(Contexts(), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, _log);

    private RecordingStreamingDevice Device()
    {
        var device = new RecordingStreamingDevice(Serial)
        {
            SdCardConfiguration = new SdCardDeviceConfiguration
            {
                AnalogPortCount = 1, DigitalPortCount = 0, TimestampFrequencyHz = Hz, DeviceSerialNumber = Serial, DevicePartNumber = "Nq1",
                FirmwareVersion = "3.10.0", FullScaleCount = 4096, CalibrationValues = [(1.0, 0.0)], PortRange = [10.0], InternalScaleM = [1.0],
            },
        };
        device.OnDownload = (name, _) =>
        {
            device.DownloadProgress!.Report(new SdCardTransferProgress { BytesReceived = 10, FileName = name });
            device.DownloadProgress!.Report(new SdCardTransferProgress { BytesReceived = _card[name].Length, FileName = name });
            var path = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".bin");
            _tempFiles.Add(path);
            File.WriteAllBytes(path, _card[name]);
            return Task.FromResult(new SdCardDownloadResult
            {
                FileName = Path.GetFileName(name), SizeInBytes = _card[name].Length, Duration = TimeSpan.Zero, FilePath = path,
            });
        };
        return device;
    }

    private IEnumerable<double> Seconds(int session)
    {
        using var context = Contexts().CreateDbContext();
        return [.. context.Samples.Where(s => s.LoggingSessionID == session).OrderBy(s => s.TimestampTicks).Select(s => s.TimestampTicks)
            .AsEnumerable().Select(ticks => Math.Round((new DateTime(ticks) - Start).TotalSeconds, 5))];
    }

    /// <summary>A log whose first reading is this long after the start of the recording, with a reading each 0.1 s.</summary>
    private static byte[] Log(double seconds, int readings)
    {
        using var log = new MemoryStream();
        new DaqifiOutMessage { TimestampFreq = Hz, AnalogInPortNum = 1, DeviceSn = 777 }.WriteDelimitedTo(log);
        for (var i = 0; i < readings; i++)
        {
            new DaqifiOutMessage
            {
                MsgTimeStamp = unchecked(FirstTick + (uint)(ulong)Math.Round((seconds + i * 0.1) * Hz)), AnalogInData = { 2048 + i },
            }.WriteDelimitedTo(log);
        }

        return log.ToArray();
    }

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    private IDbContextFactory<LoggingContext> Contexts() => TestDatabase.Contexts(DatabasePath);

    private sealed class Progress(Action<ImportProgress> handler) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => handler(value);
    }
}
