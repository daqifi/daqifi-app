using System.Globalization;
using System.Text;
using Daqifi.Core.Export;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Exporter;

/// <summary>
/// Pins the exact bytes a logged session exports as, so a change to how
/// <see cref="LoggingSessionSampleSource"/> reads the database cannot change a single one of them.
///
/// <para>
/// The expected files in <c>Fixtures/export-golden/</c> were written by the sample source as it was
/// BEFORE the export throughput change (main at 0147f213), from the session seeded below. They are
/// the oracle: regenerate them only for a change that is meant to alter the CSV. The relative and
/// averaged files were regenerated once for Daqifi.Core 2.2.0, which writes relative time to 100 ns
/// (daqifi-core#1181) and counts an averaging window in timestamps (daqifi-core#1183).
/// </para>
///
/// <para>
/// The session is chosen to make a reordering or a mis-built channel key visible: two devices whose
/// name and serial number contain the <c>:</c> the key is joined with, non-ASCII names, a header that
/// needs quoting, a channel that misses some timestamps (an empty cell), two readings at one
/// timestamp for one channel (the exporter keeps the LAST, so row order matters), rows inserted out
/// of channel order inside a timestamp (an averaged window counts rows, so row order matters there
/// too), and a second session interleaved in time that must not leak in.
/// </para>
/// </summary>
public sealed class ExportGoldenOutputTests : IDisposable
{
    private const int SessionId = 7;
    private const int OtherSessionId = 8;

    private readonly string _root;
    private readonly IDbContextFactory<LoggingContext> _contexts;

    public ExportGoldenOutputTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "daqifi-export-golden-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _contexts = TestDatabase.Contexts(Path.Combine(_root, "DAQiFiDatabase.db"));
        using var context = _contexts.CreateDbContext();
        context.Database.EnsureCreated();
        Seed(context);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort — a leftover temp directory must not fail a test */ }
        catch (UnauthorizedAccessException) { /* ditto */ }
    }

    [Theory]
    [InlineData("absolute-all.csv", false, null)]
    [InlineData("relative-all.csv", true, null)]
    [InlineData("absolute-average-3.csv", false, 3)]
    [InlineData("relative-average-4.csv", true, 4)]
    public async Task A_seeded_multi_device_session_exports_byte_for_byte_as_before(
        string goldenFile, bool relativeTime, int? averageWindow)
    {
        var actual = await ExportAsync(relativeTime, averageWindow);

        var expected = await File.ReadAllBytesAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "export-golden", goldenFile));
        Assert.Equal(NormalizeNewlines(expected), NormalizeNewlines(actual));
    }

    /// <summary>
    /// The import, older versions of the app and scripts read a decimal point, so a system with a
    /// decimal comma does not change the numbers, with a semicolon either. The tip of the SEMICOLON
    /// setting says so.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(3)]
    public async Task A_system_with_a_decimal_comma_and_a_semicolon_delimiter_still_gets_decimal_points(int? averageWindow)
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            var lines = Encoding.UTF8.GetString(await ExportAsync(true, averageWindow, ';')).Split('\n');

            Assert.Contains(";20.", lines[1], StringComparison.Ordinal);
            Assert.All(lines[1..], line => Assert.DoesNotContain(',', line));
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    /// <summary>
    /// Runs the export the way <see cref="OptimizedLoggingSessionExporter"/> does, but with a fixed
    /// comma delimiter rather than the user's setting, so the bytes cannot depend on a global that
    /// another test may change. A progress sink is passed so the sample count is asked for, as it is
    /// in the app.
    /// </summary>
    private async Task<byte[]> ExportAsync(bool relativeTime, int? averageWindow, char delimiter = ',')
    {
        var source = new LoggingSessionSampleSource(new LoggingSession { ID = SessionId }, _contexts);
        using var buffer = new MemoryStream();
        await using (var writer = new StreamWriter(buffer, new UTF8Encoding(false), leaveOpen: true))
        {
            await new CsvExporter().ExportAsync(source, writer, new CsvExportOptions
            {
                Delimiter = delimiter,
                UseRelativeTime = relativeTime,
                AverageWindow = averageWindow,
                // Core 2.1.0 writes each absolute time with its UTC offset, in this zone (or the
                // machine's when unset). A fixed zone keeps the fixtures the same on every machine.
                TimeZone = TimeZoneInfo.Utc,
            }, new SynchronousProgress(), CancellationToken.None);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// The exporter ends rows with <see cref="Environment.NewLine"/>, which is the platform's choice
    /// and not the sample source's, and git may rewrite a checked-out fixture's line endings. Both
    /// sides are compared with LF endings so the fixtures hold on every platform.
    /// </summary>
    private static byte[] NormalizeNewlines(byte[] bytes) =>
        Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal));

    private static void Seed(LoggingContext context)
    {
        var start = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc).AddTicks(1_234_567);
        const string nyquist = "Nyquist";
        const string nyquistSerial = "SN:0042";
        const string rig = "Rig:Ä";
        const string rigSerial = "日本-1";

        var rows = new List<DataSample>();
        void Add(int sessionId, long offsetTicks, string device, string serial, string channel, double value) =>
            rows.Add(new DataSample
            {
                LoggingSessionID = sessionId,
                DeviceName = device,
                DeviceSerialNo = serial,
                ChannelName = channel,
                Color = "#FF0288D1",
                Type = ChannelType.Analog,
                TimestampTicks = start.Ticks + offsetTicks,
                Value = value,
            });

        const long tenMs = TimeSpan.TicksPerMillisecond * 10;
        for (var i = 0; i < 9; i++)
        {
            // A late, irregular timestamp for the last tick, so relative time is not a clean series.
            var t = i < 8 ? i * tenMs : 8 * tenMs + 3_217;

            // Out of column order on purpose: the source must hand rows over in the database's
            // order, not a sorted one.
            Add(SessionId, t, rig, rigSerial, "Température °C", 20.5 + i * 0.125);
            Add(SessionId, t, nyquist, nyquistSerial, "AI10", -0.000123 * (i + 1));
            Add(SessionId, t, nyquist, nyquistSerial, "AI0", 1.5 + i);
            if (i % 3 != 1)
            {
                // Missing at every third timestamp: an empty cell in the plain export, and a
                // window with fewer readings in the averaged one.
                Add(SessionId, t, nyquist, nyquistSerial, "AI2", 12345.678901234 / (i + 1));
            }

            Add(SessionId, t, rig, rigSerial, "電圧 ⚡", i % 2 == 0 ? 1e300 : -2.5e-300);
            Add(SessionId, t, rig, rigSerial, "a,b", i * 3.0);

            if (i == 4)
            {
                // A second reading for one channel at one timestamp. The exporter keeps the last one
                // it is handed, so this cell changes if the rows arrive in another order.
                Add(SessionId, t, nyquist, nyquistSerial, "AI0", 999.25);
            }

            // Another session's rows, interleaved in time, that must not appear.
            Add(OtherSessionId, t + 1, nyquist, nyquistSerial, "AI0", -77);
        }

        // Finalized, with the count the app persists when a recording stops.
        context.Sessions.Add(new LoggingSession
        {
            ID = SessionId, Name = "Golden", SessionStart = start,
            SampleCount = rows.Count(r => r.LoggingSessionID == SessionId),
        });
        context.Sessions.Add(new LoggingSession { ID = OtherSessionId, Name = "Other", SessionStart = start });
        context.Samples.AddRange(rows);
        context.SaveChanges();
    }

    /// <summary>Accepts progress reports inline, so nothing is posted to another thread.</summary>
    private sealed class SynchronousProgress : IProgress<int>
    {
        public void Report(int value) { }
    }
}
