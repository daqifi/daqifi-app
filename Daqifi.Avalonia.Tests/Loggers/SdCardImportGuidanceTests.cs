using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The exact notes of an import that has more than one, and their order: what the values are comes
/// first, then what is missing. The tests of each single note are beside the rule that makes it.
/// </summary>
public sealed class SdCardImportGuidanceTests : IDisposable
{
    private const string RawCounts = "Calibration unknown: values are raw counts, not volts. To get volts, import the log through the device that recorded it. ";
    private const string SameName = "Another folder on the SD card holds a log with the same name, so the app cannot tell which channels this log recorded. " +
                                    "Its values are raw counts, not volts. ";
    private const string NotScaled = "The log was imported without scaling for one or more channels: the app could not use the scale expression of the recording. ";
    private const string NoRecord = "The log was imported without scaling: the app has no record of the scale expressions that were on during the recording. ";
    private const string Rejected = "The scale expression gave no valid result for some readings, and they were left out. ";
    private const string TwoUnits = "The log has raw counts and volts. The readings that do not have the unit of the first reading were left out. ";
    private const string ByPosition = "The log does not say which analog channels it recorded, so the analog channels are named by their position in the log " +
                                      "(AI0, AI1, ...), not by their channel number. ";
    private const string NaN = "Some readings in the log were NaN (they had no numeric value) and were left out.";

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "daqifi-avalonia-tests", "sd-guidance-" + Guid.NewGuid().ToString("N"));

    public SdCardImportGuidanceTests()
    {
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(DatabasePath), DatabasePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");

    public static TheoryData<string, bool, bool, int, string> Logs => new()
    {
        { "refused", false, false, 4, NotScaled + Rejected + TwoUnits + ByPosition + NaN },
        { "refused", true, false, 5, RawCounts + NotScaled + TwoUnits + ByPosition + NaN },
        { "refused", true, true, 5, SameName + NotScaled + TwoUnits + ByPosition + NaN },
        { "not known", false, false, 5, NoRecord + TwoUnits + ByPosition + NaN },
        { "none", false, false, 5, TwoUnits + ByPosition + NaN },
    };

    /// <summary>
    /// A log of 7 readings: one is NaN, one has the second unit, and there are no channel numbers. No
    /// note may say that all other readings were imported.
    /// </summary>
    [Theory]
    [MemberData(nameof(Logs))]
    public async Task The_notes_have_this_order(string scaling, bool rawFirst, bool sameName, int stored, string expected)
    {
        var result = await Import(
            Entries([[1, 2, 3], [4, double.NaN, 6]], rawFirst),
            new SdCardSessionImporter.ImportChannelHints(
                SameNameInAnotherFolder: sameName,
                // AI0 has a result for 4 only, and the app refuses the expression of AI1.
                Scales: scaling == "refused" ? new Dictionary<int, string> { [0] = "Sqrt(x - 3)", [1] = "x * * 2" }
                    : scaling == "none" ? new Dictionary<int, string>() : null,
                DeviceHasScaling: true));

        Assert.True(result.SessionPersisted);
        Assert.Equal(stored, result.SamplesImported);
        Assert.Equal(expected, result.OutcomeGuidance);
        Assert.True(result.GuidanceNamesFile);
    }

    /// <summary>A log that gives nothing to store says why, and nothing else.</summary>
    [Theory]
    [InlineData(1.0, true, "The scale expression of the recording gave no valid result for any reading, so nothing could be stored")]
    [InlineData(double.NaN, false, "Every reading in the log was NaN (it had no numeric value), so nothing could be stored")]
    [InlineData(null, false, "The log contained no samples")]
    public async Task A_log_with_nothing_to_store_says_why(double? reading, bool scaled, string why)
    {
        var result = await Import(
            Entries(reading is { } value ? [[value]] : [], rawFirst: false, secondUnit: false),
            new SdCardSessionImporter.ImportChannelHints(
                Scales: scaled ? new Dictionary<int, string> { [0] = "Sqrt(x - 3)" } : null, DeviceHasScaling: true));

        Assert.False(result.SessionPersisted);
        Assert.Equal($"{why}, so no session was created.", result.OutcomeGuidance);
        Assert.False(result.GuidanceNamesFile);
    }

    private Task<SdCardImportResult> Import(
        IAsyncEnumerable<SdCardLogEntry> entries, SdCardSessionImporter.ImportChannelHints hints) =>
        new SdCardSessionImporter(
                TestDatabase.Contexts(DatabasePath), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, new RecordingAppLogger(),
                new SdCardLogChannelStore(Path.Combine(_directory, SdCardLogChannelStore.FILE_NAME)))
            .ImportSessionAsync(
                new SdCardLogSession("log_20261222_101500.bin", new DateTime(2026, 12, 22), null, entries),
                progress: null, CancellationToken.None, hints);

    private static async IAsyncEnumerable<SdCardLogEntry> Entries(double[][] values, bool rawFirst, bool secondUnit = true)
    {
        for (var i = 0; i < values.Length; i++) { yield return Entry(i, values[i], rawFirst); }
        if (secondUnit) { yield return Entry(values.Length, [1], !rawFirst); }
        await Task.CompletedTask;
    }

    private static SdCardLogEntry Entry(int index, double[] values, bool raw) => new()
    {
        Timestamp = new DateTime(2026, 12, 22).AddMilliseconds(index * 10),
        AnalogValues = values,
        DigitalData = 0,
        AnalogTimestamps = null,
        SourceAnalogValueUnit = raw ? SdCardAnalogValueUnit.RawAdcCodes : SdCardAnalogValueUnit.Volts,
    };
}
