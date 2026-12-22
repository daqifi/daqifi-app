using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Issue #1355: an import from the SD card named its channels AI0 and DI0, where a recording to the app has the
/// names that the user typed. The record of the log now has the names of the start of the recording, and
/// also the colours (#1378): the import gave each channel the default colour of its number.
/// </summary>
public sealed class SdCardImportNameTests : IDisposable
{
    private const string FileName = "log_20261222_101500.bin";
    private const string Serial = "334";

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "daqifi-avalonia-tests", "sd-names-" + Guid.NewGuid().ToString("N"));

    private readonly SdCardLogChannelStore _store;

    public SdCardImportNameTests()
    {
        Directory.CreateDirectory(_directory);
        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(DatabasePath), DatabasePath);
        _store = new SdCardLogChannelStore(StorePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private string DatabasePath => Path.Combine(_directory, "DAQiFiDatabase.db");
    private string StorePath => Path.Combine(_directory, SdCardLogChannelStore.FILE_NAME);

    /// <summary>
    /// The samples and the channel list have the names of the record, and the list keeps the input of
    /// each one. A channel that the user did not name has its input label, "DIO3", as in a recording to
    /// the app. A channel that the record does not have, and a log with no names, get "AI5" and "DI3".
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_channels_have_the_names_of_the_recording(bool named)
    {
        var names = new Dictionary<string, string> { ["AI0"] = "Motor temp", ["DIO1"] = "Door", ["DIO3"] = "DIO3" };

        var result = await Import(new SdCardSessionImporter.ImportChannelHints(
            Digital: [1, 3],
            Scales: new Dictionary<int, string> { [0] = "x * 10" },
            Names: named ? names : null));

        RecordedChannel[] expected = named
            ? [new("AI1", "AI1", false), new("DIO3", "DIO3", false), new("Door", "DIO1", false), new("Motor temp", "AI0", true)]
            : [new("AI0", "AI0", true), new("AI1", "AI1", false), new("DI1", "DI1", false), new("DI3", "DI3", false)];
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        var list = Assert.Single(context.SessionDeviceMetadata.AsNoTracking()).ReadChannels();
        Assert.Equal(expected, list.OrderBy(c => c.Name, StringComparer.Ordinal));
        Assert.Equal(
            expected.Select(c => c.Name),
            context.Samples.AsNoTracking().Where(s => s.LoggingSessionID == result.Session.ID)
                .Select(s => s.ChannelName).Distinct().AsEnumerable().Order(StringComparer.Ordinal));
        Assert.Equal(string.Empty, result.OutcomeGuidance);
    }

    /// <summary>A name comes back as the user typed it, and a record under a folder keeps it (#1085).</summary>
    [Theory]
    [InlineData("Motor, \"temp\"; 1:2")]
    [InlineData(" a\tb\r\nc%2C ")]
    [InlineData("Température °C 温度")]
    public void A_name_survives_the_file(string name)
    {
        var names = new Dictionary<string, string> { ["AI0"] = name, ["DIO1"] = "Door" };
        _store.Record(Serial, FileName, new SdCardLogChannels([0], [1], new Dictionary<int, string>(), names));
        _store.Bind(Serial, "P001/" + FileName, _store.Find(Serial, FileName)!);

        var reopened = new SdCardLogChannelStore(StorePath);

        Assert.Equal(names, reopened.Find(Serial, FileName)!.Names);
        Assert.Equal(names, reopened.Find(Serial, "P001/" + FileName)!.Names);
        Assert.Equal(2, File.ReadAllLines(StorePath).Length);
    }

    /// <summary>A line from before the app kept the names gives none, also after it is bound to a path.</summary>
    [Theory]
    [InlineData("0,1\t3")]
    [InlineData("0,1\t3\t0:x%2A10")]
    public void An_old_line_has_no_names(string fields)
    {
        File.WriteAllText(StorePath, $"{Serial}\t{FileName}\t{fields}\n");

        var old = _store.Find(Serial, FileName);
        Assert.NotNull(old);
        Assert.Null(old.Names);

        _store.Bind(Serial, "P001/" + FileName, old);
        Assert.Null(_store.Find(Serial, "P001/" + FileName)!.Names);
    }

    /// <summary>
    /// A channel has the colour of the recording. One with no colour in the record, or with a text that
    /// is not a colour, has the default colour of its number, and the import tells the user nothing.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_channels_have_the_colours_of_the_recording(bool recorded)
    {
        var defaults = ColoursOf(await Import(new SdCardSessionImporter.ImportChannelHints(Digital: [1, 3])));
        var colours = new Dictionary<string, string> { ["AI0"] = "#ff123456", ["DIO1"] = "Red", ["DIO3"] = "not a colour" };

        var result = await Import(new SdCardSessionImporter.ImportChannelHints(Digital: [1, 3], Colors: recorded ? colours : null));

        var expected = new Dictionary<string, string>(defaults);
        if (recorded) { (expected["AI0"], expected["DI1"]) = ("#ff123456", "Red"); }
        Assert.Equal(expected, ColoursOf(result));
        Assert.Equal(string.Empty, result.OutcomeGuidance);
    }

    /// <summary>
    /// The colours go through the file, also with a record that is bound to a folder (#1085). Without the
    /// colours the line is as an older app writes it, and it stays readable.
    /// </summary>
    [Fact]
    public void The_colours_survive_the_file()
    {
        var names = new Dictionary<string, string> { ["AI0"] = "Motor temp", ["DIO1"] = "Door" };
        var colours = new Dictionary<string, string> { ["AI0"] = "#ff123456", ["DIO1"] = "Red" };
        _store.Record(Serial, "old.bin", new SdCardLogChannels([0], [1], new Dictionary<int, string>(), names));
        _store.Record(Serial, FileName, new SdCardLogChannels([0], [1], new Dictionary<int, string>(), names, colours));
        _store.Bind(Serial, "P001/" + FileName, _store.Find(Serial, FileName)!);

        var reopened = new SdCardLogChannelStore(StorePath);

        Assert.Equal(6, File.ReadAllLines(StorePath)[0].Split('\t').Length);
        Assert.Equal(names, reopened.Find(Serial, "old.bin")!.Names);
        Assert.Null(reopened.Find(Serial, "old.bin")!.Colors);
        Assert.Equal(colours, reopened.Find(Serial, FileName)!.Colors);
        Assert.Equal(colours, reopened.Find(Serial, "P001/" + FileName)!.Colors);
    }

    private Dictionary<string, string> ColoursOf(SdCardImportResult result)
    {
        using var context = TestDatabase.Contexts(DatabasePath).CreateDbContext();
        return context.Samples.AsNoTracking().Where(s => s.LoggingSessionID == result.Session.ID)
            .Select(s => new { s.ChannelName, s.Color }).Distinct().ToDictionary(s => s.ChannelName, s => s.Color);
    }

    private Task<SdCardImportResult> Import(SdCardSessionImporter.ImportChannelHints hints)
    {
        var log = new SdCardLogSession(FileName, new DateTime(2026, 12, 22), null, Entries());
        return new SdCardSessionImporter(
                TestDatabase.Contexts(DatabasePath), SdCardSessionImporter.DOWNLOAD_STALL_TIMEOUT, new RecordingAppLogger(), _store)
            .ImportSessionAsync(log, progress: null, CancellationToken.None, hints);

        static async IAsyncEnumerable<SdCardLogEntry> Entries()
        {
            for (var i = 0; i < 4; i++)
            {
                yield return new SdCardLogEntry
                {
                    Timestamp = new DateTime(2026, 12, 22).AddMilliseconds(i * 10),
                    // Stated by the file, so the import does not have to guess them by position.
                    AnalogChannelNumbers = [0, 1],
                    AnalogValues = [1, 2],
                    DigitalData = 0b1010,
                    HasDigitalData = true,
                    AnalogTimestamps = null,
                    SourceAnalogValueUnit = SdCardAnalogValueUnit.Volts,
                };
                await Task.Yield();
            }
        }
    }
}
