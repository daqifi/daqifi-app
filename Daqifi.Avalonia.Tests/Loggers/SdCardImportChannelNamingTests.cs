using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Avalonia.Media;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;
using CoreDigitalChannel = Daqifi.Core.Channel.DigitalChannel;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Issue #777: an SD card log of AI5 alone imported as "AI0", with sixteen digital channels of 0
/// beside it, and a sample count about 17 times too high.
///
/// <para>
/// A protobuf log carries only the values of the channels that were enabled, in ascending channel
/// order, and nothing that says which channels those are. The importer named each value by its
/// position, so the one value of an AI5 log became AI0. It also wrote a row for every digital port
/// of the device on every entry, enabled or not: firmware writes the digital port only when a
/// digital channel is enabled, and the parser reads a port that is not there as 0.
/// </para>
///
/// <para>
/// The fix: the app records the channels Core says a log started with (daqifi-core#1100), keyed by
/// the file name the device gives the log, and gives the analog set to Core's parse
/// (<see cref="SdCardParseOptions.AnalogChannelNumbers"/>), which names and scales each value by its
/// channel (daqifi-core#1088). The import names each value as Core does. With nothing to name them
/// it keeps the position and says so. A digital channel gets rows only when the record says it was
/// enabled, or, without a record, when its bit is set somewhere in the log.
/// </para>
/// </summary>
public sealed class SdCardImportChannelNamingTests : IDisposable
{
    private const string FileName = "log_20261205_101500.bin";
    /// <summary>This test's board, in the decimal form Core gives a serial in.</summary>
    private const ulong SerialNumber = 777;
    private const string Serial = "777";

    /// <summary>The time points of the log; small, the rule does not depend on the size.</summary>
    private const int TimePoints = 12;

    /// <summary>
    /// Digital-only frames enough to fill Core's configuration scan (512 messages, the default
    /// <see cref="SdCardParseOptions.ConfigurationScanMessageLimit"/>) before the first analog value.
    /// </summary>
    private const int DigitalFramesPastCoresScan = 512;

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "daqifi-avalonia-tests", "sd-import-777-" + Guid.NewGuid().ToString("N"));

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    private static readonly DateTime SampleBase = new(2026, 12, 5, 10, 15, 0, DateTimeKind.Utc);

    private readonly RecordingAppLogger _log = new();

    private readonly SdCardLogChannelStore _store;

    public SdCardImportChannelNamingTests()
    {
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(Factory(), DatabasePath);
        _store = new SdCardLogChannelStore(Path.Combine(_directory, SdCardLogChannelStore.FILE_NAME));
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    #region The issue's case: AI5 alone

    /// <summary>
    /// The defect, end to end through the real protobuf parser: a log of AI5 alone, with no digital
    /// channel, downloaded from the device that recorded it. Against the unfixed importer this gave
    /// AI0 plus DI0 to DI15 and 17 samples per time point.
    /// </summary>
    [Fact]
    public async Task A_log_of_AI5_alone_imports_as_AI5_with_no_digital_channels()
    {
        _store.Record(Serial, FileName, new SdCardLogChannels([5], []));
        var device = Nyquist(enabledAnalog: [0]); // the channels changed after the log: the record wins

        var result = await Importer().ImportFromDeviceAsync(device, FileName);

        Assert.True(result.SessionPersisted);
        Assert.Equal(["AI5"], ChannelsOf(result.Session.ID));
        Assert.Equal(TimePoints, result.SamplesImported);
        Assert.Equal(1, result.ChannelCount);
        Assert.Equal(string.Empty, result.OutcomeGuidance);
    }

    /// <summary>
    /// The issue's second run plus a digital channel: AI0, AI1 and DI3. The log sets DI3 and also
    /// a line no channel was enabled on (DI0); only the recorded digital channel gets rows.
    /// </summary>
    [Fact]
    public async Task Only_the_recorded_channels_get_rows()
    {
        var session = Session(TimePoints, analogPerEntry: 2, digital: i => i % 2 == 0 ? 0b1001u : 0u, named: [0, 1]);
        var recorded = new SdCardSessionImporter.ImportChannelHints(Digital: [3]);

        var result = await Importer().ImportSessionAsync(session, null, CancellationToken.None, recorded);

        Assert.Equal(["AI0", "AI1", "DI3"], ChannelsOf(result.Session.ID));
        Assert.Equal(TimePoints * 3, result.SamplesImported);
        Assert.Equal(3, result.ChannelCount);

        // One DI3 row per time point, 1 where the bit is set and 0 where it is not.
        var di3 = ValuesOf(result.Session.ID, "DI3");
        Assert.Equal(Enumerable.Range(0, TimePoints).Select(i => i % 2 == 0 ? 1.0 : 0.0), di3);
    }

    /// <summary>
    /// Two non-adjacent channels: each value takes the channel number Core gives it, position for
    /// position. A swap here would silently exchange two sensors' data.
    /// </summary>
    [Fact]
    public async Task Values_are_matched_to_the_channels_Core_names()
    {
        var session = Session(TimePoints, analogPerEntry: 2, digital: _ => 0u, named: [2, 7]);

        var result = await Importer().ImportSessionAsync(
            session, null, CancellationToken.None, new SdCardSessionImporter.ImportChannelHints(Digital: []));

        Assert.Equal(["AI2", "AI7"], ChannelsOf(result.Session.ID));

        // Value 0 of entry i is i, value 1 is i + 0.25 (see Session).
        Assert.Equal(Enumerable.Range(0, TimePoints).Select(i => (double)i), ValuesOf(result.Session.ID, "AI2"));
        Assert.Equal(Enumerable.Range(0, TimePoints).Select(i => i + 0.25), ValuesOf(result.Session.ID, "AI7"));
    }

    #endregion

    #region No record

    /// <summary>
    /// Review of PR #792: the channels enabled on the device NOW are not evidence of what a log
    /// recorded. Record AI0, switch the device to AI5, import with no record: the value must stay
    /// AI0's, at AI0's calibration (5.0 V at half scale on its 10 V port), named by position and
    /// marked — not renamed to AI5 and rescaled to 2.6 V from the current settings.
    /// </summary>
    [Fact]
    public async Task Without_a_record_the_devices_current_channels_neither_rename_nor_rescale()
    {
        var device = Nyquist(enabledAnalog: [5], configure: DifferentAi0AndAi5);

        var result = await Importer().ImportFromDeviceAsync(device, FileName);

        Assert.Equal(["AI0"], ChannelsOf(result.Session.ID));
        Assert.All(ValuesOf(result.Session.ID, "AI0"), v => Assert.Equal(5.0, v, precision: 9));
        Assert.Equal(SdCardImportGuidance.AnalogNamesByPosition, result.OutcomeGuidance);
    }

    /// <summary>
    /// No record and a device whose enabled set is the wrong size: that set cannot be the one that
    /// wrote the log, so the values keep their position and the user is told the names are not
    /// channel numbers, instead of being told "AI0" as a fact.
    /// </summary>
    [Fact]
    public async Task Without_a_matching_source_the_values_are_named_by_position_and_the_user_is_told()
    {
        var device = Nyquist(enabledAnalog: [3, 4]);

        var result = await Importer().ImportFromDeviceAsync(device, FileName);

        Assert.Equal(["AI0"], ChannelsOf(result.Session.ID));
        Assert.Equal(SdCardImportGuidance.AnalogNamesByPosition, result.OutcomeGuidance);
    }

    /// <summary>
    /// A record whose size does not match the log is set aside, with a warning: it cannot name the
    /// values, and naming them from it would be a confident wrong answer. The value keeps AI0's
    /// name and AI0's calibration (5.0 V at half scale), not AI5's (2.6 V).
    /// </summary>
    /// <remarks>
    /// Review of PR #970: also when 512 digital-only frames come first. Core's configuration scan
    /// then ends before the first analog value and measures no width, and the stale record was
    /// taken as fitting.
    /// </remarks>
    [Theory]
    [InlineData(0)]
    [InlineData(DigitalFramesPastCoresScan)]
    public async Task A_record_of_the_wrong_size_is_not_used(int digitalOnlyFirst)
    {
        _store.Record(Serial, FileName, new SdCardLogChannels([5, 6], []));
        var device = Nyquist(enabledAnalog: [5, 6], configure: DifferentAi0AndAi5);
        device.OnDownload = (name, _) => Task.FromResult(WriteOneChannelLog(name, digitalOnlyFirst: digitalOnlyFirst));

        var result = await Importer().ImportFromDeviceAsync(device, FileName);

        Assert.Equal(["AI0"], ChannelsOf(result.Session.ID));
        Assert.All(ValuesOf(result.Session.ID, "AI0"), v => Assert.Equal(5.0, v, precision: 9));
        Assert.Equal(SdCardImportGuidance.AnalogNamesByPosition, result.OutcomeGuidance);
        Assert.Contains(_log.Warnings, w => w.Contains("does not name them", StringComparison.Ordinal));
    }

    /// <summary>
    /// The same for a file imported with no device: a record of the wrong size names nothing, also
    /// when Core's scan ends before the first analog value (review of PR #970).
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(DigitalFramesPastCoresScan)]
    public async Task A_file_with_a_record_of_the_wrong_size_is_named_by_position(int digitalOnlyFirst)
    {
        _store.Record(Serial, FileName, new SdCardLogChannels([5, 6], []));
        var path = WriteLog(Path.Combine(_directory, FileName), headerSerial: SerialNumber, digitalOnlyFirst: digitalOnlyFirst);

        var result = await Importer().ImportFromFileAsync(path);

        Assert.Equal(["AI0"], ChannelsOf(result.Session.ID));
        Assert.Equal(
            $"{SdCardImportGuidance.CalibrationUnknownRawCounts} {SdCardImportGuidance.AnalogNamesByPosition}",
            result.OutcomeGuidance);
        Assert.Contains(_log.Warnings, w => w.Contains("does not name them", StringComparison.Ordinal));
    }

    /// <summary>
    /// The control for the delayed first analog value: a record of the right size still names it,
    /// and Core scales it with AI5's coefficients (2.6 V at half scale).
    /// </summary>
    [Fact]
    public async Task A_record_of_the_right_size_names_a_value_that_comes_after_the_scan()
    {
        _store.Record(Serial, FileName, new SdCardLogChannels([5], []));
        var device = Nyquist(enabledAnalog: [5], configure: DifferentAi0AndAi5);
        device.OnDownload = (name, _) => Task.FromResult(WriteOneChannelLog(name, digitalOnlyFirst: DigitalFramesPastCoresScan));

        var result = await Importer().ImportFromDeviceAsync(device, FileName);

        Assert.Equal(["AI5"], ChannelsOf(result.Session.ID));
        Assert.All(ValuesOf(result.Session.ID, "AI5"), v => Assert.Equal(2.6, v, precision: 9));
        Assert.Equal(string.Empty, result.OutcomeGuidance);
    }

    /// <summary>
    /// A log with a value for every channel of the connected device: the position IS the channel
    /// number, whatever the device has enabled now, so there is nothing to warn about.
    /// </summary>
    [Fact]
    public async Task A_log_of_every_channel_needs_no_record()
    {
        var session = Session(TimePoints, analogPerEntry: 4, digital: _ => 0u);
        var device = new SdCardSessionImporter.ImportChannelHints(DeviceAnalogPortCount: 4);

        var result = await Importer().ImportSessionAsync(session, null, CancellationToken.None, device);

        Assert.Equal(["AI0", "AI1", "AI2", "AI3"], ChannelsOf(result.Session.ID));
        Assert.Equal(string.Empty, result.OutcomeGuidance);
    }

    /// <summary>
    /// No record and no digital line ever set: nothing says a digital channel was logged, so no
    /// digital rows — this is the 16-channels-of-0 half of the issue.
    /// </summary>
    [Fact]
    public async Task Without_a_record_a_log_with_no_digital_line_set_gets_no_digital_rows()
    {
        var session = Session(TimePoints, analogPerEntry: 1, digital: _ => 0u, digitalPorts: 16);

        var result = await Importer().ImportSessionAsync(session, null, CancellationToken.None);

        Assert.DoesNotContain(ChannelsOf(result.Session.ID), name => name.StartsWith("DI", StringComparison.Ordinal));
        Assert.Equal(TimePoints, result.SamplesImported);
    }

    /// <summary>
    /// No record, and line 2 goes high only late in the log: it gets a row at EVERY time point,
    /// including the zeros before its first 1, so its trace starts with the log. Lines that never
    /// go high get none.
    /// </summary>
    [Fact]
    public async Task Without_a_record_a_digital_line_that_is_set_anywhere_gets_a_row_at_every_time_point()
    {
        var session = Session(TimePoints, analogPerEntry: 1, digital: i => i == TimePoints - 1 ? 0b100u : 0u, digitalPorts: 16);

        var result = await Importer().ImportSessionAsync(session, null, CancellationToken.None);

        Assert.Equal(["AI0", "DI2"], ChannelsOf(result.Session.ID));
        var di2 = ValuesOf(result.Session.ID, "DI2");
        Assert.Equal(TimePoints, di2.Count);
        Assert.Equal(1.0, di2[^1]);
        Assert.All(di2.Take(TimePoints - 1), v => Assert.Equal(0.0, v));
        Assert.Equal(TimePoints * 2, result.SamplesImported);
    }

    /// <summary>
    /// A CSV or JSON log does not say how many digital lines the board has, so without a record every line that is
    /// set in it counts. Core gives such a CSV log a port of one line, because it has one digital column.
    /// </summary>
    [Theory]
    [InlineData("csv", "ain0_ts,ain0_val,dio_ts,dio_val\n42000,100,42000,0\n84000,100,84000,2147483656\n")]
    [InlineData("json", "{\"ts\":42000,\"di\":[{\"ts\":42000,\"mask\":4294967295,\"val\":0}],\"ai\":[{\"ch\":0,\"val\":100}]}\n{\"ts\":84000,\"di\":[{\"ts\":84000,\"mask\":4294967295,\"val\":2147483656}],\"ai\":[{\"ch\":0,\"val\":100}]}\n")]
    public async Task Without_a_record_a_text_log_keeps_every_digital_line_that_is_set(string format, string content)
    {
        var path = Path.Combine(_directory, $"copied.{format}");
        await File.WriteAllTextAsync(path, content);

        var result = await Importer().ImportFromFileAsync(path);

        Assert.Equal(["AI0", "DI3", "DI31"], ChannelsOf(result.Session.ID));
        Assert.Equal([0.0, 1.0], ValuesOf(result.Session.ID, "DI3"));
    }

    /// <summary>A bit past the device's digital port is not a channel, so it gets no row.</summary>
    [Theory]
    [InlineData(1, FileName)]
    [InlineData(16, FileName)]
    [InlineData(1, "log_20261205_101500.json")]
    public async Task A_bit_past_the_digital_port_is_not_a_channel(int digitalPorts, string fileName)
    {
        var session = Session(TimePoints, analogPerEntry: 1, digital: _ => 1u << 20, digitalPorts, fileName: fileName);

        var result = await Importer().ImportSessionAsync(session, null, CancellationToken.None);

        Assert.Equal(["AI0"], ChannelsOf(result.Session.ID));
    }

    #endregion

    #region Review of PR #792

    /// <summary>
    /// A file copied to this computer whose name matches a log ANOTHER board recorded must not
    /// take that board's channels: two boards can give two logs the same name. The file states the
    /// serial of the board that wrote it, and only a record of that serial names its channels.
    /// </summary>
    [Fact]
    public async Task A_copied_file_does_not_take_the_channels_another_board_recorded_under_its_name()
    {
        _store.Record("123", FileName, new SdCardLogChannels([5], []));
        var path = WriteLogStatingSerial(Path.Combine(_directory, FileName), serial: 777);

        var result = await Importer().ImportFromFileAsync(path);

        Assert.Equal(["AI0"], ChannelsOf(result.Session.ID));
        // No device and no calibration in the file: the values are raw counts as well (#801).
        Assert.Equal(
            $"{SdCardImportGuidance.CalibrationUnknownRawCounts} {SdCardImportGuidance.AnalogNamesByPosition}",
            result.OutcomeGuidance);
    }

    /// <summary>The control: the same file, recorded by the board it states, takes that record.</summary>
    [Fact]
    public async Task A_file_takes_the_record_of_the_board_it_states()
    {
        _store.Record("777", FileName, new SdCardLogChannels([5], []));
        var path = WriteLogStatingSerial(Path.Combine(_directory, FileName), serial: 777);

        var result = await Importer().ImportFromFileAsync(path);

        Assert.Equal(["AI5"], ChannelsOf(result.Session.ID));
        // No device and no calibration in the file: the only note is that the values are raw counts.
        Assert.Equal(SdCardImportGuidance.CalibrationUnknownRawCounts, result.OutcomeGuidance);
    }

    /// <summary>
    /// The doubt about a name must stay with the session after the import result is closed: the
    /// saved session name says how its channel numbers were found, and says nothing when the
    /// record found them.
    /// </summary>
    [Theory]
    [InlineData(new[] { 5 }, null, "")]
    [InlineData(null, new[] { 5 }, SdCardSessionImporter.NamesByPositionSuffix)]
    [InlineData(null, new[] { 3, 4 }, SdCardSessionImporter.NamesByPositionSuffix)]
    public async Task The_saved_session_name_says_when_the_channel_numbers_are_not_certain(
        int[]? recorded, int[]? enabledOnDevice, string expectedSuffix)
    {
        if (recorded != null)
        {
            _store.Record(Serial, FileName, new SdCardLogChannels(recorded, []));
        }

        var result = await Importer().ImportFromDeviceAsync(Nyquist(enabledAnalog: enabledOnDevice ?? [0]), FileName);

        using var context = Factory().CreateDbContext();
        var saved = context.Sessions.AsNoTracking().Single(s => s.ID == result.Session.ID);
        Assert.Equal("SD Import - log_20261205_101500" + expectedSuffix, saved.Name);
    }

    /// <summary>
    /// Core 2.0 scaled a .bin value with the coefficients of the channel at its position, so the
    /// one value of an AI5 log got AI0's (daqifi-core#1088). With the record given to the parse,
    /// the value must carry AI5's: here AI0 is a 10 V port with no offset, AI5 a 5 V port with a
    /// 0.1 V offset, so half scale is 2.6 V on AI5 and would be 5.0 V with AI0's coefficients.
    /// </summary>
    /// <remarks>
    /// Both shapes of log: firmware 3.9.1's, whose sd_metadata frame completed Core 2.0's
    /// configuration scan before the first sample (third review of PR #792), and one with no header.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_AI5_value_is_scaled_with_AI5s_coefficients_not_AI0s(bool firmwareHeader)
    {
        _store.Record(Serial, FileName, new SdCardLogChannels([5], []));
        var device = Nyquist(enabledAnalog: [5], configure: DifferentAi0AndAi5);
        device.OnDownload = (name, _) =>
            Task.FromResult(WriteOneChannelLog(name, headerSerial: firmwareHeader ? SerialNumber : null));

        var result = await Importer().ImportFromDeviceAsync(device, FileName);

        Assert.Equal(["AI5"], ChannelsOf(result.Session.ID));
        Assert.All(ValuesOf(result.Session.ID, "AI5"), v => Assert.Equal(2.6, v, precision: 9));
    }

    /// <summary>
    /// Review of PR #1189 (#1085): two bucket folders hold a log of one name, each with one channel
    /// of a different number. The app records a log start by its file name only, so the second
    /// recording replaced the first record. The P001 log then took AI0 and its 5 V calibration in
    /// place of AI5 and 2.6 V. A record found while the name was unique is now bound to the path, so
    /// the P001 log keeps AI5; the P002 log, whose bare record can belong to either folder, is named
    /// by position and the user is told.
    /// </summary>
    [Fact]
    public async Task Two_folders_with_one_log_name_keep_their_own_channels()
    {
        var p001 = "P001/" + FileName;
        var p002 = "P002/" + FileName;
        _store.Record(Serial, FileName, new SdCardLogChannels([5], []));
        var device = Nyquist(enabledAnalog: [5], configure: DifferentAi0AndAi5);
        device.SdCardFiles = [new SdCardFile { FileName = FileName, RelativePath = p001 }];

        var first = await Importer().ImportFromDeviceAsync(device, p001);
        Assert.Equal(["AI5"], ChannelsOf(first.Session.ID));
        Assert.All(ValuesOf(first.Session.ID, "AI5"), v => Assert.Equal(2.6, v, precision: 9));

        // A second log of the same name, with AI0, lands in P002.
        _store.Record(Serial, FileName, new SdCardLogChannels([0], []));
        device.SdCardFiles =
        [
            new SdCardFile { FileName = FileName, RelativePath = p001 },
            new SdCardFile { FileName = FileName, RelativePath = p002 },
        ];

        var again = await Importer().ImportFromDeviceAsync(device, p001);
        Assert.Equal(["AI5"], ChannelsOf(again.Session.ID));
        Assert.All(ValuesOf(again.Session.ID, "AI5"), v => Assert.Equal(2.6, v, precision: 9));

        var other = await Importer().ImportFromDeviceAsync(device, p002);
        AssertKeptAsCountsBecauseOfTheName(other);
    }

    /// <summary>
    /// The same two folders, never imported before the second recording: neither log can tell
    /// which bare record is its own, so neither takes one.
    /// </summary>
    [Fact]
    public async Task A_bare_record_is_not_used_while_two_folders_hold_the_name()
    {
        _store.Record(Serial, FileName, new SdCardLogChannels([5], []));
        var device = Nyquist(enabledAnalog: [5], configure: DifferentAi0AndAi5);
        device.SdCardFiles =
        [
            new SdCardFile { FileName = FileName, RelativePath = "P001/" + FileName },
            new SdCardFile { FileName = FileName, RelativePath = "P002/" + FileName },
        ];

        var result = await Importer().ImportFromDeviceAsync(device, "P001/" + FileName);

        AssertKeptAsCountsBecauseOfTheName(result);
    }

    /// <summary>
    /// The guard of review 2 on PR #1189: a log whose channels cannot be told is not converted with
    /// AI0's calibration (5 V for the 2048 count). It keeps its raw count, the session says counts,
    /// and the user is told why before reading a value.
    /// </summary>
    private void AssertKeptAsCountsBecauseOfTheName(SdCardImportResult result, bool laterPart = false)
    {
        Assert.True(result.SessionPersisted);
        Assert.Equal(["AI0"], ChannelsOf(result.Session.ID));
        Assert.All(ValuesOf(result.Session.ID, "AI0"), v => Assert.Equal(2048.0, v, precision: 9));
        using (var context = Factory().CreateDbContext())
        {
            Assert.True(context.Sessions.Single(s => s.ID == result.Session.ID).AnalogValuesAreRawCounts);
        }
        Assert.Equal(
            $"{SdCardImportGuidance.SameNameRawCounts} {SdCardImportGuidance.AnalogNamesByPosition}"
            + (laterPart ? " " + SdCardImportGuidance.LaterPartOfARecording : ""),
            result.OutcomeGuidance);
    }

    /// <summary>
    /// Review 3 on PR #1189: the import stops after the samples are committed and before the last
    /// update of the session (a SQLite trigger refuses it, as a crash would leave it). The row must
    /// already say raw counts, so that after the startup recovery (Importing to ImportFailed) the
    /// session still exports counts and not "2048 V".
    /// </summary>
    [Fact]
    public async Task An_import_that_stops_before_its_last_update_already_says_counts()
    {
        _store.Record(Serial, FileName, new SdCardLogChannels([5], []));
        var device = Nyquist(enabledAnalog: [5], configure: DifferentAi0AndAi5);
        device.SdCardFiles =
        [
            new SdCardFile { FileName = FileName, RelativePath = "P001/" + FileName },
            new SdCardFile { FileName = FileName, RelativePath = "P002/" + FileName },
        ];
        using (var context = Factory().CreateDbContext())
        {
            // NEW.Status = 0 is SessionStatus.Complete.
            Assert.Equal(0, (int)SessionStatus.Complete);
            context.Database.ExecuteSqlRaw(
                "CREATE TRIGGER stop_the_last_update BEFORE UPDATE OF Status ON Sessions " +
                "WHEN NEW.Status = 0 BEGIN SELECT RAISE(ABORT, 'stopped by the test'); END;");
        }

        var result = await Importer().ImportFromDeviceAsync(device, "P001/" + FileName);

        Assert.False(result.SessionPersisted);
        using (var context = Factory().CreateDbContext())
        {
            context.Database.ExecuteSqlRaw("DROP TRIGGER stop_the_last_update;");
            // The startup recovery: a row left Importing becomes ImportFailed, and nothing else.
            context.Sessions.Where(s => s.Status == SessionStatus.Importing)
                .ExecuteUpdate(set => set.SetProperty(s => s.Status, SessionStatus.ImportFailed));
        }

        var saved = StoredSession(result.Session.ID);
        Assert.NotEqual(SessionStatus.Complete, saved.Status);
        Assert.True(saved.AnalogValuesAreRawCounts);
        var csv = await ExportThroughTheDialog(saved.ID);
        Assert.Contains($"AI0 ({LoggingSessionSampleSource.RAW_COUNTS_UNIT})", csv[0], StringComparison.Ordinal);
        Assert.DoesNotContain("(V)", csv[0], StringComparison.Ordinal);
        Assert.Equal("2048", csv[1].Split(',')[^1]);
    }

    /// <summary>
    /// A float log is in volts. A batch never marks it as counts, so an import of it that stops
    /// early leaves it in volts too.
    /// </summary>
    [Fact]
    public async Task A_float_log_is_never_marked_as_counts_by_a_batch()
    {
        var device = Nyquist(enabledAnalog: [5], configure: DifferentAi0AndAi5);
        device.OnDownload = (name, _) => Task.FromResult(WriteOneChannelLog(name, floatVolts: 2.0f));
        device.SdCardFiles =
        [
            new SdCardFile { FileName = FileName, RelativePath = "P001/" + FileName },
            new SdCardFile { FileName = FileName, RelativePath = "P002/" + FileName },
        ];

        var result = await Importer().ImportFromDeviceAsync(device, "P001/" + FileName);

        Assert.False(StoredSession(result.Session.ID).AnalogValuesAreRawCounts);
        Assert.All(ValuesOf(result.Session.ID, "AI0"), v => Assert.Equal(2.0, v, precision: 6));
    }

    /// <summary>
    /// The guard is for an unknown channel set only. A log of every channel the device has needs
    /// no record (the position is the channel number), so it keeps its volts with two folders too.
    /// </summary>
    [Fact]
    public async Task A_log_of_every_channel_keeps_its_volts_while_two_folders_hold_the_name()
    {
        var device = Nyquist(enabledAnalog: [0]);
        device.OnDownload = (name, _) => Task.FromResult(WriteSixteenChannelLog(name));
        device.SdCardFiles =
        [
            new SdCardFile { FileName = FileName, RelativePath = "P001/" + FileName },
            new SdCardFile { FileName = FileName, RelativePath = "P002/" + FileName },
        ];

        var result = await Importer().ImportFromDeviceAsync(device, "P001/" + FileName);

        Assert.Equal(16, result.ChannelCount);
        Assert.DoesNotContain(SdCardImportGuidance.SameNameRawCounts, result.OutcomeGuidance);
        using var context = Factory().CreateDbContext();
        Assert.False(context.Sessions.Single(s => s.ID == result.Session.ID).AnalogValuesAreRawCounts);
    }

    /// <summary>
    /// A CSV log names each column's channel, and Core already scales it by that channel
    /// (daqifi-core#849), so the importer must not scale it a second time.
    /// </summary>
    [Fact]
    public async Task A_CSV_value_that_Core_scaled_by_its_channel_is_not_scaled_again()
    {
        const string csvName = "log_20261205_101500.csv";
        _store.Record(Serial, csvName, new SdCardLogChannels([5], []));
        var device = Nyquist(enabledAnalog: [5], configure: DifferentAi0AndAi5);
        device.OnDownload = (name, _) => Task.FromResult(WriteAi5Csv(name));

        var result = await Importer().ImportFromDeviceAsync(device, csvName);

        Assert.Equal(["AI5"], ChannelsOf(result.Session.ID));
        Assert.All(ValuesOf(result.Session.ID, "AI5"), v => Assert.Equal(2.6, v, precision: 9));
    }

    /// <summary>
    /// Review of PR #792: a float value in a .bin log is already in volts, and Core passes it
    /// through without scaling. The per-channel parse must leave it at 2.0 V on AI5 — an app-side
    /// re-scaling turned it into 1.1 V once.
    /// </summary>
    [Fact]
    public async Task A_float_value_is_kept_as_logged()
    {
        _store.Record(Serial, FileName, new SdCardLogChannels([5], []));
        var device = Nyquist(enabledAnalog: [5], configure: DifferentAi0AndAi5);
        device.OnDownload = (name, _) => Task.FromResult(WriteOneChannelLog(name, floatVolts: 2.0f));

        var result = await Importer().ImportFromDeviceAsync(device, FileName);

        Assert.Equal(["AI5"], ChannelsOf(result.Session.ID));
        Assert.All(ValuesOf(result.Session.ID, "AI5"), v => Assert.Equal(2.0, v, precision: 6));
    }

    /// <summary>
    /// Reviews of PR #792: a card moved to another board. The file states it was written by board
    /// 456 and is read through board 777, which has a same-name record with AI5 and DI3. Neither the
    /// reader's record nor its calibration belongs to the log. Core refuses the parse
    /// (daqifi-core#1100), so the import stops before a session exists, for a raw and for a float
    /// log alike, and says where to import it.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(2.0f)]
    public async Task A_card_read_through_another_board_is_refused_before_a_session_exists(float? floatVolts)
    {
        _store.Record(Serial, FileName, new SdCardLogChannels([5], [3]));
        _store.Record("456", FileName, new SdCardLogChannels([5], []));
        var device = Nyquist(enabledAnalog: [5], configure: DifferentAi0AndAi5);
        device.OnDownload = (name, _) => Task.FromResult(WriteOneChannelLog(name, floatVolts, headerSerial: 456));

        var refusal = await Assert.ThrowsAsync<SdCardLogFromAnotherDeviceException>(
            () => Importer().ImportFromDeviceAsync(device, FileName));

        Assert.Equal("456", refusal.RecorderSerial);
        using var context = Factory().CreateDbContext();
        Assert.Empty(context.Sessions.AsNoTracking().ToList());
        Assert.Empty(context.AllSamples());

        // What the user is told: an expected condition, per file, with the one remedy.
        var failure = SdCardFailureClassifier.Classify(refusal);
        Assert.True(failure.IsExpectedDeviceCondition);
        Assert.False(failure.IsCardUnavailable);
        Assert.Equal(SdCardFailureClassifier.OTHER_DEVICE_LOG_GUIDANCE, failure.Guidance);
    }

    #endregion

    #region One row per time point (#800)

    /// <summary>
    /// Issue #800: an AI0 + AI1 + DIO0 import gave DI0 one row more than each analog channel. One
    /// entry held digital data and no analog values, and it got a digital row anyway. Such an entry
    /// is not an analog time point, so it gets no digital row: with a record of the digital
    /// channels and without one (the second pass), and wherever the entry is in the log.
    /// </summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(TimePoints / 2, true)]
    [InlineData(TimePoints, true)]
    [InlineData(0, false)]
    [InlineData(TimePoints, false)]
    public async Task An_entry_with_no_analog_values_gets_no_digital_row(int position, bool recorded)
    {
        var entries = Enumerable.Repeat((Analog: 2, Digital: 1u), TimePoints).ToList();
        entries.Insert(position, (Analog: 0, Digital: 1u));
        var session = new SdCardLogSession(FileName, SampleBase, DigitalPorts(16), Entries(entries));
        var hints = recorded
            ? new SdCardSessionImporter.ImportChannelHints(Digital: [0])
            : new SdCardSessionImporter.ImportChannelHints();

        var result = await Importer().ImportSessionAsync(session, null, CancellationToken.None, hints);

        Assert.Equal(["AI0", "AI1", "DI0"], ChannelsOf(result.Session.ID));
        Assert.All(["AI0", "AI1", "DI0"], channel => Assert.Equal(TimePoints, ValuesOf(result.Session.ID, channel).Count));
        Assert.Equal(TimePoints * 3, result.SamplesImported);
        Assert.Contains(_log.Informations, line => line.Contains("1 entry held digital data", StringComparison.Ordinal));
    }

    /// <summary>
    /// Firmware 3.9.1 and older leave the digital value out of an analog message when more than one
    /// waits. The log does not say what the lines were then, so the entry gets no digital row, with a
    /// record and without one. A 0 there showed a line that stays high as if it went low.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_entry_with_no_digital_data_gets_no_digital_row(bool recorded)
    {
        var session = new SdCardLogSession(FileName, SampleBase, DigitalPorts(16), Backlog());
        var hints = recorded
            ? new SdCardSessionImporter.ImportChannelHints(Digital: [0])
            : new SdCardSessionImporter.ImportChannelHints();

        var result = await Importer().ImportSessionAsync(session, null, CancellationToken.None, hints);

        Assert.Equal([1, 1], ValuesOf(result.Session.ID, "DI0"));
        Assert.Equal([0, 1, 2, 3], ValuesOf(result.Session.ID, "AI0"));

        static async IAsyncEnumerable<SdCardLogEntry> Backlog()
        {
            for (var i = 0; i < 4; i++)
            {
                var hasDigital = i is 0 or 3;
                yield return new SdCardLogEntry
                {
                    Timestamp = SampleBase.AddMilliseconds(i * 10),
                    AnalogValues = [i],
                    DigitalData = hasDigital ? 1u : 0u,
                    HasDigitalData = hasDigital,
                    AnalogTimestamps = null,
                    SourceAnalogValueUnit = SdCardAnalogValueUnit.Volts,
                };
                await Task.Yield();
            }
        }
    }

    /// <summary>
    /// A digital-only log has no analog values in any entry, so every entry is a time point and
    /// gets its digital row, with a record and without one.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Every_entry_of_a_digital_only_log_gets_a_digital_row(bool recorded)
    {
        var entries = Enumerable.Range(0, TimePoints).Select(i => (Analog: 0, Digital: (uint)(i % 2))).ToList();
        var session = new SdCardLogSession(FileName, SampleBase, DigitalPorts(16), Entries(entries));
        var hints = recorded
            ? new SdCardSessionImporter.ImportChannelHints(Digital: [0])
            : new SdCardSessionImporter.ImportChannelHints();

        var result = await Importer().ImportSessionAsync(session, null, CancellationToken.None, hints);

        Assert.Equal(["DI0"], ChannelsOf(result.Session.ID));
        Assert.Equal(Enumerable.Range(0, TimePoints).Select(i => (double)(i % 2)), ValuesOf(result.Session.ID, "DI0"));
        Assert.False(StoredSession(result.Session.ID).AnalogValuesAreRawCounts);
    }

    #endregion

    #region Raw counts with no calibration (#801)

    /// <summary>
    /// Issue #801: a raw .bin imported from a file with no device connected. Firmware 3.9.1's
    /// header states no calibration, so Core gives the raw counts (2048) unchanged. They must be
    /// stored and labelled as raw counts, never as volts: the session says so, the CSV header says
    /// so, and the user is told. Whatever the first reading is: a first code of 2 or 0 must not
    /// make the log read as volts (review of #812).
    /// </summary>
    [Theory]
    [InlineData(2048)]
    [InlineData(2)]
    [InlineData(0)]
    public async Task A_raw_bin_imported_with_no_device_is_stored_and_labelled_as_raw_counts(int firstCode)
    {
        var path = WriteLog(Path.Combine(_directory, FileName), headerSerial: SerialNumber, firstRaw: firstCode);

        var result = await Importer().ImportFromFileAsync(path);

        var values = ValuesOf(result.Session.ID, "AI0");
        Assert.Equal(firstCode, values[0]);
        Assert.All(values.Skip(1), v => Assert.Equal(2048.0, v));
        var saved = StoredSession(result.Session.ID);
        Assert.True(saved.AnalogValuesAreRawCounts);
        Assert.StartsWith(SdCardImportGuidance.CalibrationUnknownRawCounts, result.OutcomeGuidance, StringComparison.Ordinal);
        var csv = await ExportThroughTheDialog(saved.ID);
        Assert.Contains($"AI0 ({LoggingSessionSampleSource.RAW_COUNTS_UNIT})", csv[0], StringComparison.Ordinal);
        Assert.DoesNotContain("(V)", csv[0], StringComparison.Ordinal);
        Assert.Equal([firstCode.ToString(), "2048"], csv.Skip(1).Take(2).Select(line => line.Split(',')[^1]));
    }

    /// <summary>
    /// A .bin that states its calibration (resolution, port range, coefficients) is scaled by Core
    /// with no device: half scale on a 10 V port is 5.0 V. Those values are volts, so nothing says
    /// raw counts.
    /// </summary>
    [Fact]
    public async Task A_bin_that_states_its_calibration_is_scaled_to_volts_with_no_device()
    {
        var path = WriteLog(Path.Combine(_directory, FileName), headerSerial: SerialNumber, calibrated: true);

        var result = await Importer().ImportFromFileAsync(path);

        Assert.All(ValuesOf(result.Session.ID, "AI0"), v => Assert.Equal(5.0, v, precision: 9));
        var saved = StoredSession(result.Session.ID);
        Assert.False(saved.AnalogValuesAreRawCounts);
        Assert.DoesNotContain(SdCardImportGuidance.CalibrationUnknownRawCounts, result.OutcomeGuidance, StringComparison.Ordinal);
        var header = (await ExportThroughTheDialog(saved.ID))[0];
        Assert.DoesNotContain(LoggingSessionSampleSource.RAW_COUNTS_UNIT, header, StringComparison.Ordinal);
        Assert.Contains("AI0 (V)", header, StringComparison.Ordinal);
    }

    /// <summary>
    /// A float value in a .bin is already volts, and Core passes it through and says so
    /// (daqifi-core#1089). The session stays in volts, also when every float is a whole number (a
    /// constant 2.0 V or 0.0 V, review of #812): a whole number is no proof of a count.
    /// </summary>
    [Theory]
    [InlineData(2.5f)]
    [InlineData(2.0f)]
    [InlineData(0.0f)]
    public async Task A_float_bin_imported_with_no_device_is_not_labelled_raw_counts(float volts)
    {
        var path = WriteLog(Path.Combine(_directory, FileName), headerSerial: SerialNumber, floatVolts: volts);

        var result = await Importer().ImportFromFileAsync(path);

        Assert.All(ValuesOf(result.Session.ID, "AI0"), v => Assert.Equal(volts, v, precision: 6));
        Assert.False(StoredSession(result.Session.ID).AnalogValuesAreRawCounts);
        Assert.DoesNotContain(SdCardImportGuidance.CalibrationUnknownRawCounts, result.OutcomeGuidance, StringComparison.Ordinal);
    }

    /// <summary>
    /// The control: the same raw log downloaded from the device that recorded it is scaled with the
    /// device's calibration, so it is volts.
    /// </summary>
    [Fact]
    public async Task A_raw_bin_imported_from_its_device_is_volts()
    {
        var result = await Importer().ImportFromDeviceAsync(Nyquist(enabledAnalog: [0]), FileName);

        Assert.All(ValuesOf(result.Session.ID, "AI0"), v => Assert.Equal(5.0, v, precision: 9));
        Assert.False(StoredSession(result.Session.ID).AnalogValuesAreRawCounts);
    }

    #endregion

    #region The record

    /// <summary>
    /// The record the device makes when it starts a log is the channel set Core reports for it
    /// (daqifi-core#1100): the enabled analog and digital channels, ascending. Core also sets the
    /// digital port enable from its own set, so the app sends none of its own: the board gets one.
    /// The record also keeps the scale expression of each channel that applies one (#1345): not one
    /// that is off, and not one that the app refuses. The names are those of a recording to the app that
    /// starts now, so two equal names stay apart, and a later rename does not change them. The same
    /// applies to the colours (#1378).
    /// </summary>
    [Theory]
    [InlineData("x * 2", false)]
    [InlineData("x * * 2", true)]
    public async Task Starting_a_log_records_the_channels_Core_reports_and_sends_one_port_enable(
        string scaleOfAi7, bool ai7ScalingOn)
    {
        // Core 2.1.0 empties the device's error queue before an SD log start (daqifi-core#1131).
        using var device = new CoreBackedBenchDevice(analogInputs: 8, digitalChannels: 2, usb: true, answersErrorQueue: true);
        device.DeviceSerialNo = "SD917" + Guid.NewGuid().ToString("N");
        var ai7 = device.AddAnalogInput(7, "AI7");
        var ai5 = device.AddAnalogInput(5, "AI5");
        device.AddChannel(ai7);
        device.AddChannel(ai5);
        ai5.ScaleExpression = "x * 10 + 5";
        ai5.IsScalingActive = true;
        ai7.ScaleExpression = scaleOfAi7;
        ai7.IsScalingActive = ai7ScalingOn;
        ai5.Name = ai7.Name = "Motor temp";
        ai5.ChannelColorBrush = Brush.Parse("#123456");
        var defaultOfAi7 = ai7.ChannelColorText!;
        device.SwitchMode(DeviceMode.LogToDevice);

        // The user renames an input after the start command and before the board confirms it. The
        // log keeps the names and the colours it started with (#1355, #1378).
        var renamed = 0;
        device.AfterSend = command =>
        {
            if (command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal))
            {
                ai5.Name = "Pump";
                ai5.ChannelColorBrush = Brush.Parse("#654321");
                renamed++;
            }
        };

        await Task.Run(device.StartSdCardLogging).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, renamed);
        Assert.Single(device.Sent, command => command.StartsWith("DIO:PORt:ENAble", StringComparison.Ordinal));
        var fileName = Regex.Match(string.Join('\n', device.Sent), @"log_\d{8}_\d{6}\.bin").Value;
        var recorded = SdCardLogChannelStore.Default.Find(device.DeviceSerialNo, fileName);
        Assert.NotNull(recorded);
        Assert.Equal([5, 7], recorded.Analog);
        Assert.Empty(recorded.Digital);
        Assert.Equal(new Dictionary<int, string> { [5] = "x * 10 + 5" }, recorded.Scales);
        Assert.Equal(
            new Dictionary<string, string> { ["AI5"] = "Motor temp", ["AI7"] = "Motor temp (AI7)" }, recorded.Names);
        Assert.Equal(new Dictionary<string, string> { ["AI5"] = "#ff123456", ["AI7"] = defaultOfAi7 }, recorded.Colors);
    }

    /// <summary>The record is found by serial and file name, and survives a new store instance.</summary>    /// <summary>The record is found by serial and file name, and survives a new store instance.</summary>
    [Fact]
    public void A_record_is_found_by_serial_and_file_name()
    {
        _store.Record(Serial, FileName, new SdCardLogChannels([5], [1, 2]));
        var reopened = new SdCardLogChannelStore(Path.Combine(_directory, SdCardLogChannelStore.FILE_NAME));

        var found = reopened.Find(Serial, FileName);

        Assert.NotNull(found);
        Assert.Equal([5], found.Analog);
        Assert.Equal([1, 2], found.Digital);
        Assert.Null(reopened.Find("SN-OTHER", FileName));
        Assert.Null(reopened.Find(Serial, "log_20261205_101501.bin"));
    }

    /// <summary>
    /// A split part of a recorded log, and a path to it, find the log's record. The firmware names a
    /// part with <c>-N</c> ahead of the extension, from 1 to 9999 and with no zero in front.
    /// </summary>
    [Theory]
    [InlineData("log_20261205_101500-1.bin", true)]
    [InlineData("P001/log_20261205_101500-12.bin", true)]
    [InlineData("log_20261205_101500-9999.bin", true)]
    [InlineData("P001/log_20261205_101500.bin", true)]
    [InlineData("log_20261205_1015001.bin", false)]
    [InlineData("log_20261205_101500_0001.bin", false)]
    [InlineData("log_20261205_101500-x.bin", false)]
    [InlineData("log_20261205_101500-.bin", false)]
    [InlineData("log_20261205_101500-0.bin", false)]
    [InlineData("log_20261205_101500-01.bin", false)]
    [InlineData("log_20261205_101500-10000.bin", false)]
    [InlineData("log_20261205_101500-1.csv", false)]
    public void A_split_part_of_a_log_finds_the_logs_record(string name, bool found)
    {
        _store.Record(Serial, FileName, new SdCardLogChannels([5], []));

        Assert.Equal(found, _store.Find(Serial, name) is not null);
    }

    /// <summary>
    /// A log whose own name ends as a part's does has its own record. That one wins over the record of
    /// the log it looks like a part of, also when the other is newer or is bound to the folder.
    /// </summary>
    [Fact]
    public void A_log_with_a_name_like_a_part_finds_its_own_record_first()
    {
        _store.Record(Serial, "pump-2.bin", new SdCardLogChannels([1], []));
        _store.Record(Serial, "pump.bin", new SdCardLogChannels([5], []));
        _store.Bind(Serial, "P001/pump.bin", new SdCardLogChannels([5], []));

        Assert.Equal([1], _store.Find(Serial, "pump-2.bin")!.Analog);
        Assert.Equal([1], _store.Find(Serial, "P001/pump-2.bin")!.Analog);
        Assert.Equal([5], _store.Find(Serial, "P001/pump-3.bin")!.Analog);
    }

    /// <summary>
    /// The board goes on in <c>log_...-1.bin</c> after a write error or at the size limit. The import of
    /// that part names and scales its values with the record of the recording, as the first file.
    /// </summary>
    [Fact]
    public async Task A_split_part_is_imported_with_the_channels_of_its_recording()
    {
        const string part = "log_20261205_101500-1.bin";
        _store.Record(Serial, FileName, new SdCardLogChannels([5], []));
        var device = Nyquist(enabledAnalog: [5], configure: DifferentAi0AndAi5);

        var result = await Importer().ImportFromDeviceAsync(device, part);

        Assert.Equal(["AI5"], ChannelsOf(result.Session.ID));
        Assert.All(ValuesOf(result.Session.ID, "AI5"), v => Assert.Equal(2.6, v, precision: 9));
    }

    /// <summary>
    /// Two folders hold the recording's name, or the part's (#1085), so the record can belong to either
    /// recording. The part does not take it, and is kept as raw counts like the first file.
    /// </summary>
    [Theory]
    [InlineData(FileName)]
    [InlineData("log_20261205_101500-1.bin")]
    public async Task A_split_part_does_not_take_a_record_that_two_recordings_can_own(string nameInP002)
    {
        const string part = "P001/log_20261205_101500-1.bin";
        _store.Record(Serial, FileName, new SdCardLogChannels([5], []));
        var device = Nyquist(enabledAnalog: [5], configure: DifferentAi0AndAi5);
        device.SdCardFiles =
        [
            new SdCardFile { FileName = FileName, RelativePath = "P001/" + FileName },
            new SdCardFile { FileName = Path.GetFileName(part), RelativePath = part },
            new SdCardFile { FileName = nameInP002, RelativePath = "P002/" + nameInP002 },
        ];

        var result = await Importer().ImportFromDeviceAsync(device, part);

        AssertKeptAsCountsBecauseOfTheName(result, laterPart: true);
    }

    /// <summary>
    /// Review of PR #1502: a CSV log and a binary log can have one name with two extensions. The record
    /// of the CSV log is bound to the folder, but it is not the record of the binary log or its part.
    /// </summary>
    [Theory]
    [InlineData("P001/log_20261205_101500.bin")]
    [InlineData("P001/log_20261205_101500-1.bin")]
    public async Task A_record_of_a_log_with_another_extension_is_not_used(string path)
    {
        _store.Bind(Serial, Path.ChangeExtension(path, ".csv"), new SdCardLogChannels([1], []));
        _store.Record(Serial, FileName, new SdCardLogChannels([5], []));
        var device = Nyquist(enabledAnalog: [5], configure: DifferentAi0AndAi5);

        var result = await Importer().ImportFromDeviceAsync(device, path);

        Assert.Equal(["AI5"], ChannelsOf(result.Session.ID));
        Assert.All(ValuesOf(result.Session.ID, "AI5"), v => Assert.Equal(2.6, v, precision: 9));
    }

    /// <summary>A second record of the same log replaces the first; a bad line is skipped.</summary>
    [Fact]
    public void A_new_record_of_a_log_replaces_the_old_one_and_a_bad_line_is_skipped()
    {
        File.WriteAllText(Path.Combine(_directory, SdCardLogChannelStore.FILE_NAME), "not a record\n");
        _store.Record(Serial, FileName, new SdCardLogChannels([1], []));
        _store.Record(Serial, FileName, new SdCardLogChannels([2, 3], [0]));

        var found = _store.Find(Serial, FileName);

        Assert.NotNull(found);
        Assert.Equal([2, 3], found.Analog);
        Assert.Equal(2, File.ReadAllLines(Path.Combine(_directory, SdCardLogChannelStore.FILE_NAME)).Length);
    }

    /// <summary>The file keeps only the newest records, so it cannot grow without bound.</summary>
    [Fact]
    public void The_store_keeps_only_the_newest_records()
    {
        for (var i = 0; i <= SdCardLogChannelStore.MAX_ENTRIES; i++)
        {
            _store.Record(Serial, $"log_{i:D6}.bin", new SdCardLogChannels([i % 16], []));
        }

        Assert.Null(_store.Find(Serial, "log_000000.bin"));
        Assert.NotNull(_store.Find(Serial, $"log_{SdCardLogChannelStore.MAX_ENTRIES:D6}.bin"));
        Assert.Equal(
            SdCardLogChannelStore.MAX_ENTRIES,
            File.ReadAllLines(Path.Combine(_directory, SdCardLogChannelStore.FILE_NAME)).Length);
    }

    #endregion

    #region Colours (#863)

    /// <summary>
    /// Issue #863: an import colours each channel as the live channel of the same number is
    /// coloured, so AI0 has one colour in a recorded session and in the import beside it. The
    /// importer took the next entry of the app-wide colour counter, so after a connect had built
    /// the board's 32 channels the import's AI0 was blue and its AI1 yellow. Two imports in a row
    /// must agree too.
    /// </summary>
    [Fact]
    public async Task An_import_colours_each_channel_as_the_live_channel_of_that_number()
    {
        var device = new RecordingStreamingDevice(Serial);
        var live = new Dictionary<string, string?>
        {
            ["AI0"] = new AnalogChannel(device, new CoreAnalogChannel(0)).ChannelColorText,
            ["AI1"] = new AnalogChannel(device, new CoreAnalogChannel(1)).ChannelColorText,
            ["DI3"] = new DigitalChannel(device, new CoreDigitalChannel(3)).ChannelColorText,
        };
        var recorded = new SdCardSessionImporter.ImportChannelHints(Digital: [3]);

        var first = await Importer().ImportSessionAsync(
            Session(TimePoints, analogPerEntry: 2, digital: _ => 0b1000u, named: [0, 1]), null, CancellationToken.None, recorded);
        var second = await Importer().ImportSessionAsync(
            Session(TimePoints, analogPerEntry: 2, digital: _ => 0b1000u, named: [0, 1]), null, CancellationToken.None, recorded);

        Assert.Equal(live, ColoursOf(first.Session.ID));
        Assert.Equal(live, ColoursOf(second.Session.ID));
    }

    #endregion

    #region Helpers

    /// <summary>
    /// A Nyquist-like device with sixteen analog and sixteen digital channels, unit calibration,
    /// <paramref name="enabledAnalog"/> enabled, and a download that writes a protobuf log of
    /// <see cref="TimePoints"/> entries with ONE analog value and no digital port — what the
    /// firmware writes for AI5 alone.
    /// </summary>
    private static RecordingStreamingDevice Nyquist(
        int[] enabledAnalog,
        Func<SdCardDeviceConfiguration, SdCardDeviceConfiguration>? configure = null)
    {
        var device = new RecordingStreamingDevice(Serial)
        {
            SdCardConfiguration = (configure ?? (c => c))(new SdCardDeviceConfiguration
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
            }),
            OnDownload = (name, _) => Task.FromResult(WriteOneChannelLog(name))
        };

        for (var n = 0; n < 16; n++)
        {
            var core = new CoreAnalogChannel(n);
            core.SetEnabledForTest(enabledAnalog.Contains(n));
            device.DataChannels.Add(new AnalogChannel(device, core));
        }

        return device;
    }

    /// <summary>AI0 a 10 V port with no offset (as the base config), AI5 a 5 V port with a 0.1 V offset.</summary>
    private static SdCardDeviceConfiguration DifferentAi0AndAi5(SdCardDeviceConfiguration config)
    {
        var portRange = config.PortRange!.ToArray();
        var calibration = config.CalibrationValues!.ToArray();
        portRange[5] = 5.0;
        calibration[5] = (1.0, 0.1);
        return config with { PortRange = portRange, CalibrationValues = calibration };
    }

    /// <summary>
    /// A protobuf log at <paramref name="path"/>: when <paramref name="headerSerial"/> is given, it
    /// opens with firmware 3.9.1's sd_metadata frame (the six fields of <c>fields_sd_metadata</c>,
    /// stating that serial), then <see cref="TimePoints"/> entries of ONE analog value and no
    /// digital port: the raw half-scale code 2048 (<paramref name="firstRaw"/> in the first entry), or
    /// <paramref name="floatVolts"/> as a float.
    /// With <paramref name="calibrated"/>, the header also states a calibration, as a status
    /// message does: 4096 full scale, a 10 V range, unit slope, no offset, unit internal scale.
    /// </summary>
    private static string WriteLog(
        string path, ulong? headerSerial, float? floatVolts = null, bool calibrated = false, int firstRaw = 2048,
        int digitalOnlyFirst = 0, int width = 1)
    {
        using (var stream = File.Create(path))
        {
            if (headerSerial is { } serial)
            {
                var header = new DaqifiOutMessage
                {
                    TimestampFreq = 42_000_000,
                    AnalogInPortNum = 16,
                    DigitalPortNum = 16,
                    DeviceSn = serial,
                    DevicePn = "Nq1",
                    DeviceFwRev = "3.9.1",
                };
                if (calibrated)
                {
                    header.AnalogInRes = 4096;
                    header.AnalogInPortRange.Add(Enumerable.Repeat(10f, 16));
                    header.AnalogInCalM.Add(Enumerable.Repeat(1f, 16));
                    header.AnalogInCalB.Add(Enumerable.Repeat(0f, 16));
                    header.AnalogInIntScaleM.Add(Enumerable.Repeat(1f, 16));
                }

                header.WriteDelimitedTo(stream);
            }

            // Frames with only a digital port and no analog value, before the analog entries.
            for (var k = 0; k < digitalOnlyFirst; k++)
            {
                var digitalOnly = new DaqifiOutMessage { MsgTimeStamp = (uint)((k + 1) * 1_000) };
                digitalOnly.DigitalData = ByteString.CopyFrom(0x01);
                digitalOnly.WriteDelimitedTo(stream);
            }

            var analogStart = (uint)(digitalOnlyFirst * 1_000);
            for (var i = 0; i < TimePoints; i++)
            {
                var message = new DaqifiOutMessage { MsgTimeStamp = analogStart + (uint)((i + 1) * 420_000) };
                if (floatVolts is { } volts)
                {
                    message.AnalogInDataFloat.Add(volts);
                }
                else
                {
                    message.AnalogInData.Add(i == 0 ? firstRaw : 2048);
                    message.AnalogInData.Add(Enumerable.Repeat(2048, width - 1));
                }

                message.WriteDelimitedTo(stream);
            }
        }

        return path;
    }

    private static string WriteLogStatingSerial(string path, ulong serial) => WriteLog(path, serial);

    /// <summary>A firmware CSV log of AI5 alone: raw half-scale counts in the ain5 column.</summary>
    private static SdCardDownloadResult WriteAi5Csv(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), "daqifi-777-" + Guid.NewGuid().ToString("N") + ".csv");
        var csv = new System.Text.StringBuilder("# Device: Nyquist 1\n# Timestamp Tick Rate: 42000000 Hz\nain5_ts,ain5_val\n");
        for (var i = 0; i < TimePoints; i++)
        {
            csv.Append((i + 1) * 420_000).Append(",2048\n");
        }

        File.WriteAllText(path, csv.ToString());
        return new SdCardDownloadResult { FileName = name, SizeInBytes = new FileInfo(path).Length, Duration = TimeSpan.Zero, FilePath = path };
    }

    /// <summary>
    /// A downloaded protobuf log in the temp directory: by default as firmware 3.9.1 writes it for
    /// AI5 alone on this test's board — the sd_metadata frame, then one raw value per entry.
    /// </summary>
    /// <summary>A protobuf log with a value for each of the sixteen analog channels in every entry.</summary>
    private static SdCardDownloadResult WriteSixteenChannelLog(string name)
    {
        var path = WriteLog(
            Path.Combine(Path.GetTempPath(), "daqifi-777-" + Guid.NewGuid().ToString("N") + ".bin"), SerialNumber, width: 16);
        return new SdCardDownloadResult { FileName = name, SizeInBytes = new FileInfo(path).Length, Duration = TimeSpan.Zero, FilePath = path };
    }

    private static SdCardDownloadResult WriteOneChannelLog(
        string name, float? floatVolts = null, ulong? headerSerial = SerialNumber, int digitalOnlyFirst = 0)
    {
        var path = WriteLog(
            Path.Combine(Path.GetTempPath(), "daqifi-777-" + Guid.NewGuid().ToString("N") + ".bin"), headerSerial, floatVolts,
            digitalOnlyFirst: digitalOnlyFirst);
        return new SdCardDownloadResult { FileName = name, SizeInBytes = new FileInfo(path).Length, Duration = TimeSpan.Zero, FilePath = path };
    }

    /// <summary>
    /// A parsed log of <paramref name="count"/> entries, each with <paramref name="analogPerEntry"/>
    /// values in volts (value <c>k</c> of entry <c>i</c> is <c>i + 0.25 k</c>), named
    /// <paramref name="named"/> as Core names them, or by position when null, and the digital port
    /// <paramref name="digital"/> gives for its index.
    /// </summary>
    private static SdCardLogSession Session(
        int count, int analogPerEntry, Func<int, uint> digital, int digitalPorts = 0, int[]? named = null, string fileName = FileName)
    {
        var config = digitalPorts == 0
            ? null
            : new SdCardDeviceConfiguration
            {
                AnalogPortCount = 0,
                DigitalPortCount = digitalPorts,
                TimestampFrequencyHz = 0,
                DeviceSerialNumber = Serial,
                DevicePartNumber = "Nq1",
                FirmwareVersion = null,
                CalibrationValues = null,
            };
        return new SdCardLogSession(fileName, SampleBase, config, Entries(count, analogPerEntry, digital, named));
    }

    /// <summary>A configuration that states only a digital port of <paramref name="ports"/> lines.</summary>
    private static SdCardDeviceConfiguration DigitalPorts(int ports) => new()
    {
        AnalogPortCount = 0,
        DigitalPortCount = ports,
        TimestampFrequencyHz = 0,
        DeviceSerialNumber = Serial,
        DevicePartNumber = "Nq1",
        FirmwareVersion = null,
        CalibrationValues = null,
    };

    /// <summary>
    /// One entry per item, 10 ms apart: <c>Analog</c> values in volts (value <c>k</c> is
    /// <c>i + 0.25 k</c>) and the digital port <c>Digital</c>.
    /// </summary>
    private static async IAsyncEnumerable<SdCardLogEntry> Entries(
        IReadOnlyList<(int Analog, uint Digital)> entries,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var values = Enumerable.Range(0, entries[i].Analog).Select(k => i + 0.25 * k).ToArray();
            yield return new SdCardLogEntry { Timestamp = SampleBase.AddMilliseconds(i * 10), AnalogValues = values, DigitalData = entries[i].Digital, HasDigitalData = true, AnalogTimestamps = null, SourceAnalogValueUnit = SdCardAnalogValueUnit.Volts };
            await Task.Yield();
        }
    }

    private static async IAsyncEnumerable<SdCardLogEntry> Entries(
        int count,
        int analogPerEntry,
        Func<int, uint> digital,
        int[]? named = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var values = Enumerable.Range(0, analogPerEntry).Select(k => i + 0.25 * k).ToArray();
            yield return new SdCardLogEntry
            {
                Timestamp = SampleBase.AddMilliseconds(i * 10),
                AnalogValues = values,
                AnalogChannelNumbers = named,
                DigitalData = digital(i),
                HasDigitalData = true,
                AnalogTimestamps = null,
                SourceAnalogValueUnit = SdCardAnalogValueUnit.Volts,
            };
            await Task.Yield();
        }
    }

    private List<string> ChannelsOf(int sessionId)
    {
        using var context = Factory().CreateDbContext();
        return context.SamplesOf(sessionId)
            .Select(s => s.ChannelName)
            .Distinct()
            .AsEnumerable()
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The one colour each channel of the session is stored with.</summary>
    private Dictionary<string, string?> ColoursOf(int sessionId)
    {
        using var context = Factory().CreateDbContext();
        return context.SamplesOf(sessionId)
            .Select(s => new { s.ChannelName, s.Color })
            .Distinct()
            .AsEnumerable()
            .ToDictionary(s => s.ChannelName, s => (string?)s.Color);
    }

    private List<double> ValuesOf(int sessionId, string channelName)
    {
        using var context = Factory().CreateDbContext();
        return context.SamplesOf(sessionId)
            .Where(s => s.ChannelName == channelName)
            .OrderBy(s => s.TimestampTicks)
            .Select(s => s.Value)
            .ToList();
    }

    private LoggingSession StoredSession(int sessionId)
    {
        using var context = Factory().CreateDbContext();
        return context.Sessions.AsNoTracking().Single(s => s.ID == sessionId);
    }

    /// <summary>
    /// The lines of the CSV file the Export dialog writes for the saved session
    /// <paramref name="sessionId"/>: the dialog loads the session itself, as it does in the app
    /// (reviews of #812).
    /// </summary>
    private async Task<List<string>> ExportThroughTheDialog(int sessionId)
    {
        var path = Path.Combine(_directory, $"export-{sessionId}-{Guid.NewGuid():N}.csv");
        var dialog = new ExportDialogViewModel(Factory(), sessionId) { ExportFilePath = path };

        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.True(dialog.ExportSucceeded, dialog.ExportResultMessage);
        return File.ReadLines(path).Where(line => line.Length > 0).ToList();
    }

    private SdCardSessionImporter Importer() =>
        new(Factory(), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, _log, _store);

    private IDbContextFactory<LoggingContext> Factory() => TestDatabase.Contexts(DatabasePath);

    #endregion
}
