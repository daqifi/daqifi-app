using System.Runtime.CompilerServices;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;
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
/// The fix: the app records the enabled channels when it starts the log, keyed by the file name
/// the device gives the log, and the import names each value from that record. Without a record it
/// uses the channels the connected device has now, if their count matches the log, and says so;
/// with nothing at all it keeps the position and says that too. A digital channel gets rows only
/// when the record says it was enabled, or, without a record, when its bit is set somewhere in
/// the log.
/// </para>
/// </summary>
public sealed class SdCardImportChannelNamingTests : IDisposable
{
    private const string FileName = "log_20261205_101500.bin";
    private const string Serial = "SN-777";

    /// <summary>The time points of the log; small, the rule does not depend on the size.</summary>
    private const int TimePoints = 12;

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
        var session = Session(TimePoints, analogPerEntry: 2, digital: i => i % 2 == 0 ? 0b1001u : 0u);
        var recorded = new SdCardLogChannels([0, 1], [3]);

        var result = await Importer().ImportSessionAsync(session, null, CancellationToken.None, recorded);

        Assert.Equal(["AI0", "AI1", "DI3"], ChannelsOf(result.Session.ID));
        Assert.Equal(TimePoints * 3, result.SamplesImported);
        Assert.Equal(3, result.ChannelCount);

        // One DI3 row per time point, 1 where the bit is set and 0 where it is not.
        var di3 = ValuesOf(result.Session.ID, "DI3");
        Assert.Equal(Enumerable.Range(0, TimePoints).Select(i => i % 2 == 0 ? 1.0 : 0.0), di3);
    }

    /// <summary>
    /// Two non-adjacent channels: the values arrive in ascending channel order, so the first value
    /// is the lower channel. A swap here would silently exchange two sensors' data.
    /// </summary>
    [Fact]
    public async Task Values_are_matched_to_channels_in_ascending_order()
    {
        var session = Session(TimePoints, analogPerEntry: 2, digital: _ => 0u);

        var result = await Importer().ImportSessionAsync(
            session, null, CancellationToken.None, new SdCardLogChannels([2, 7], []));

        Assert.Equal(["AI2", "AI7"], ChannelsOf(result.Session.ID));

        // Value 0 of entry i is i, value 1 is i + 0.25 (see Session).
        Assert.Equal(Enumerable.Range(0, TimePoints).Select(i => (double)i), ValuesOf(result.Session.ID, "AI2"));
        Assert.Equal(Enumerable.Range(0, TimePoints).Select(i => i + 0.25), ValuesOf(result.Session.ID, "AI7"));
    }

    #endregion

    #region No record

    /// <summary>
    /// No record, from a connected device whose enabled channels match the log's width: the names
    /// come from the device, and the user is told they are only as good as the device's settings.
    /// </summary>
    [Fact]
    public async Task Without_a_record_the_devices_channels_name_the_values_and_the_user_is_told()
    {
        var device = Nyquist(enabledAnalog: [5]);

        var result = await Importer().ImportFromDeviceAsync(device, FileName);

        Assert.Equal(["AI5"], ChannelsOf(result.Session.ID));
        Assert.Equal(SdCardSessionImporter.AnalogNamesFromDevice, result.OutcomeGuidance);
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
        Assert.Equal(SdCardSessionImporter.AnalogNamesByPosition, result.OutcomeGuidance);
    }

    /// <summary>
    /// A record whose size does not match the log is set aside, with a warning: it cannot name the
    /// values, and naming them from it would be a confident wrong answer.
    /// </summary>
    [Fact]
    public async Task A_record_of_the_wrong_size_is_not_used()
    {
        var session = Session(TimePoints, analogPerEntry: 1, digital: _ => 0u);

        var result = await Importer().ImportSessionAsync(
            session, null, CancellationToken.None, new SdCardLogChannels([5, 6], []));

        Assert.Equal(["AI0"], ChannelsOf(result.Session.ID));
        Assert.Equal(SdCardSessionImporter.AnalogNamesByPosition, result.OutcomeGuidance);
        Assert.Contains(_log.Warnings, w => w.Contains("does not name them", StringComparison.Ordinal));
    }

    /// <summary>
    /// A log with a value for every channel of the connected device: the position IS the channel
    /// number, whatever the device has enabled now, so there is nothing to warn about.
    /// </summary>
    [Fact]
    public async Task A_log_of_every_channel_needs_no_record()
    {
        var session = Session(TimePoints, analogPerEntry: 4, digital: _ => 0u);
        var device = new SdCardSessionImporter.DeviceChannelHint(EnabledAnalog: [1], AnalogPortCount: 4);

        var result = await Importer().ImportSessionAsync(session, null, CancellationToken.None, deviceChannels: device);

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

    /// <summary>A bit past the device's digital port is not a channel, so it gets no row.</summary>
    [Fact]
    public async Task A_bit_past_the_digital_port_is_not_a_channel()
    {
        var session = Session(TimePoints, analogPerEntry: 1, digital: _ => 1u << 20, digitalPorts: 16);

        var result = await Importer().ImportSessionAsync(session, null, CancellationToken.None);

        Assert.Equal(["AI0"], ChannelsOf(result.Session.ID));
    }

    #endregion

    #region The record

    /// <summary>
    /// The record the device makes when it starts a log: the enabled analog and digital channel
    /// numbers, ascending, from Core's channel snapshot. Disabled channels are not in it.
    /// </summary>
    [Fact]
    public void Starting_a_log_records_the_enabled_channels_in_ascending_order()
    {
        var channels = new List<Daqifi.Core.Channel.IChannel>();
        foreach (var n in new[] { 7, 5, 0 })
        {
            var analog = new CoreAnalogChannel(n);
            analog.SetEnabledForTest(n != 0);
            channels.Add(analog);
        }

        var digital = new CoreDigitalChannel(3);
        digital.SetEnabledForTest(true);
        channels.Add(digital);
        channels.Add(new CoreDigitalChannel(4));

        var recorded = AbstractStreamingDevice.EnabledLogChannels(channels);

        Assert.Equal([5, 7], recorded.Analog);
        Assert.Equal([3], recorded.Digital);
    }

    /// <summary>The record is found by serial and file name, and survives a new store instance.</summary>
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
        Assert.NotNull(reopened.Find(null, FileName));
    }

    /// <summary>A split part of a recorded log, and a path to it, find the log's record.</summary>
    [Fact]
    public void A_split_part_of_a_log_finds_the_logs_record()
    {
        _store.Record(Serial, FileName, new SdCardLogChannels([5], []));

        Assert.NotNull(_store.Find(Serial, "log_20261205_101500_0001.bin"));
        Assert.NotNull(_store.Find(Serial, "0001/log_20261205_101500.bin"));
        Assert.Null(_store.Find(Serial, "log_20261205_1015001.bin"));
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

    #region Helpers

    /// <summary>
    /// A Nyquist-like device with sixteen analog and sixteen digital channels, unit calibration,
    /// <paramref name="enabledAnalog"/> enabled, and a download that writes a protobuf log of
    /// <see cref="TimePoints"/> entries with ONE analog value and no digital port — what the
    /// firmware writes for AI5 alone.
    /// </summary>
    private static RecordingStreamingDevice Nyquist(int[] enabledAnalog)
    {
        var device = new RecordingStreamingDevice(Serial)
        {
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

    private static SdCardDownloadResult WriteOneChannelLog(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), "daqifi-777-" + Guid.NewGuid().ToString("N") + ".bin");

        using (var stream = File.Create(path))
        {
            for (var i = 0; i < TimePoints; i++)
            {
                var message = new DaqifiOutMessage { MsgTimeStamp = (uint)((i + 1) * 420_000) };
                message.AnalogInData.Add(2048);
                message.WriteDelimitedTo(stream);
            }
        }

        return new SdCardDownloadResult { FileName = name, SizeInBytes = new FileInfo(path).Length, Duration = TimeSpan.Zero, FilePath = path };
    }

    /// <summary>
    /// A parsed log of <paramref name="count"/> entries, each with <paramref name="analogPerEntry"/>
    /// values (value <c>k</c> of entry <c>i</c> is <c>i + 0.25 k</c>) and the digital port
    /// <paramref name="digital"/> gives for its index.
    /// </summary>
    private static SdCardLogSession Session(int count, int analogPerEntry, Func<int, uint> digital, int digitalPorts = 0)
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
        return new SdCardLogSession(FileName, SampleBase, config, Entries(count, analogPerEntry, digital));
    }

    private static async IAsyncEnumerable<SdCardLogEntry> Entries(
        int count,
        int analogPerEntry,
        Func<int, uint> digital,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var values = Enumerable.Range(0, analogPerEntry).Select(k => i + 0.25 * k).ToArray();
            yield return new SdCardLogEntry { Timestamp = SampleBase.AddMilliseconds(i * 10), AnalogValues = values, DigitalData = digital(i), AnalogTimestamps = null };
            await Task.Yield();
        }
    }

    private List<string> ChannelsOf(int sessionId)
    {
        using var context = Factory().CreateDbContext();
        return context.Samples.AsNoTracking()
            .Where(s => s.LoggingSessionID == sessionId)
            .Select(s => s.ChannelName)
            .Distinct()
            .AsEnumerable()
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
    }

    private List<double> ValuesOf(int sessionId, string channelName)
    {
        using var context = Factory().CreateDbContext();
        return context.Samples.AsNoTracking()
            .Where(s => s.LoggingSessionID == sessionId && s.ChannelName == channelName)
            .OrderBy(s => s.TimestampTicks)
            .Select(s => s.Value)
            .ToList();
    }

    private SdCardSessionImporter Importer() =>
        new(Factory(), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, _log, _store);

    private IDbContextFactory<LoggingContext> Factory() => TestDatabase.Contexts(DatabasePath);

    #endregion
}
