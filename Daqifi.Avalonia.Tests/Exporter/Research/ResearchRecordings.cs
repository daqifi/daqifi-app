using System.Diagnostics;
using System.Globalization;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Exporter.Research;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Exporter.Research;

/// <summary>A database with recordings, and their exports: as a data file, and as the CSV file that it must agree with.</summary>
public sealed class ResearchRecordings : IDisposable
{
    internal const string SERIAL = "9090539562006014104";
    internal static readonly DateTime Start = new(2026, 6, 1, 9, 0, 0);

    private readonly IDbContextFactory<LoggingContext> _contexts;
    private int _nextSessionId;

    public ResearchRecordings()
    {
        Directory.CreateDirectory(Path.Combine(Root, "db"));
        _contexts = TestDatabase.Contexts(Path.Combine(Root, "db", "DAQiFiDatabase.db"));
        using var context = _contexts.CreateDbContext();
        context.Database.EnsureCreated();
    }

    internal string Root { get; } = Path.Combine(Path.GetTempPath(), "daqifi-research-" + Guid.NewGuid().ToString("N"));

    internal IDbContextFactory<LoggingContext> Contexts => _contexts;

    internal string[] Files => Directory.GetFiles(Root).Select(f => Path.GetFileName(f)!).Order().ToArray();

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    /// <summary>
    /// "Tank / inlet" on AI5 in °C and AI0 in volts at each time, and DIO3 at each second one, 1,000 times a second. With
    /// <paramref name="boards"/> 2, a second board has AI0 too, 0.3 ms later.
    /// </summary>
    internal LoggingSession Seed(int times = 100, int boards = 1, DateTime? start = null, int? utcOffsetMinutes = -420, string name = "Pump test °C")
    {
        var first = start ?? Start;
        using var context = _contexts.CreateDbContext();
        var session = new LoggingSession { ID = ++_nextSessionId, Name = name, SessionStart = first, UtcOffsetMinutes = utcOffsetMinutes };
        context.Sessions.Add(session);
        for (var board = 0; board < boards && times > 0; board++)
        {
            List<RecordedChannel> channels = [new("AI0", "AI0", false)];
            if (board == 0) { channels.AddRange([new("Tank / inlet", "AI5", true, "°C"), new("DIO3", "DIO3", false)]); }
            context.SessionDeviceMetadata.Add(new SessionDeviceMetadata
            {
                LoggingSessionID = session.ID, DeviceSerialNo = Serial(board), DeviceName = "Nq1", DeviceLabel = board == 0 ? "Kiln rig" : null,
                SamplingFrequencyHz = 1000, Channels = SessionDeviceMetadata.SerializeChannels(channels),
            });
        }

        context.SaveChanges();
        var samples = new List<DataSample>();
        for (var i = 0; i < times; i++)
        {
            for (var board = 0; board < boards; board++)
            {
                var ticks = first.Ticks + i * 10_000L + board * 3_001;
                Add("AI0", ChannelType.Analog, Math.Sin(i / 50.0 + board) * 2.5 + 1 / 3.0);
                if (board > 0) { continue; }

                Add("Tank / inlet", ChannelType.Analog, 20 + i % 4096 * 0.0125);
                if (i % 2 == 0) { Add("DIO3", ChannelType.Digital, i / 2 % 2); }

                void Add(string channel, ChannelType type, double value) => samples.Add(new DataSample
                {
                    LoggingSessionID = session.ID, DeviceName = "", DeviceSerialNo = Serial(board), ChannelName = channel, Color = "#FFD32F2F",
                    Type = type, TimestampTicks = ticks, Value = value,
                });
            }
        }

        context.Database.OpenConnection();
        var connection = (Microsoft.Data.Sqlite.SqliteConnection)context.Database.GetDbConnection();
        if (samples.Count > 0)
        {
            using var transaction = connection.BeginTransaction();
            SampleChunkStore.Append(connection, session.ID, samples);
            transaction.Commit();
        }

        return new LoggingSession { ID = session.ID, Name = name };

        static string Serial(int board) => board == 0 ? SERIAL : "9090539562006017777";
    }

    internal async Task<string> ExportAsync(ExportFileType type, LoggingSession session, int? window = null)
    {
        var path = Path.Combine(Root, $"{session.ID}.{type.Extension}");
        Assert.True(await new ResearchExporter(_contexts).ExportAsync(type.Create!, session, path, window, replaceExisting: true));
        return path;
    }

    /// <summary>The CSV export of all samples, with relative times.</summary>
    internal string ExportCsv(LoggingSession session)
    {
        var path = Path.Combine(Root, $"{session.ID}.csv");
        Assert.True(new OptimizedLoggingSessionExporter(_contexts).ExportLoggingSession(session, path, true, null!, CancellationToken.None, 0, 1));
        return path;
    }

    /// <summary>The times and the values of each column of the CSV export. An empty cell is left out.</summary>
    internal Dictionary<string, (double[] Seconds, double[] Values)> Csv(LoggingSession session)
    {
        var rows = File.ReadAllLines(ExportCsv(session)).Select(l => l.Split(Daqifi.Desktop.Models.DaqifiSettings.Instance.CsvDelimiter)).ToList();
        return rows[0].Select((header, c) => (header, c)).Skip(1).ToDictionary(h => h.header, h =>
        {
            var cells = rows.Skip(1).Where(r => r[h.c].Length > 0).ToList();
            return (cells.Select(r => Number(r[0])).ToArray(), cells.Select(r => Number(r[h.c])).ToArray());
        });
    }

    /// <summary>The same for a channel of a data file, where NaN is an empty cell.</summary>
    internal static (double[] Seconds, double[] Values) Filled(double[] seconds, double[] values)
    {
        Assert.Equal(seconds.Length, values.Length);
        var has = Enumerable.Range(0, values.Length).Where(i => !double.IsNaN(values[i])).ToList();
        return ([.. has.Select(i => seconds[i])], [.. has.Select(i => values[i])]);
    }

    /// <summary>Runs <c>check_export.py</c>, which reads the file with the libraries that labs use.</summary>
    internal static void CheckWithPython(string csv, string path)
    {
        using var process = Process.Start(new ProcessStartInfo(PythonTheoryAttribute.Python!)
        {
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, "Exporter", "Research", "check_export.py"), csv, path },
            RedirectStandardError = true,
        })!;
        var errors = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, errors);
    }

    private static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);
}
