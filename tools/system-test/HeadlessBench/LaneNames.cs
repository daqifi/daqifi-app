using Avalonia.Controls;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using EFCore.BulkExtensions;
using ChannelType = Daqifi.Core.Channel.ChannelType;

// The names of the digital lanes in Logged Data (issue #1278), kept out of Program.cs like
// StatsCardFit.cs. It runs in the legend-chip-trim state, which seeds these sessions for it.
//
// At 1200x700 the session header, the overview and the VISIBLE RANGE card leave a plot of 176 px.
// Four lanes beside two analog channels were 11 px high there, and only DIO0 and DIO2 had a name.

internal static partial class HeadlessBench
{
    /// <summary>The sessions to check: two analog channels and this many digital ones.</summary>
    private static readonly (int SessionId, int Digital)[] LaneNameSessions = [(3, 4), (4, 8)];

    private static long SeedLaneNames(LoggingContext db, DateTime start)
    {
        long seeded = 0;
        foreach (var (id, digital) in LaneNameSessions)
        {
            var samples = Enumerable.Range(0, LegendSeedSamples)
                .SelectMany(i => Enumerable.Range(0, 2 + digital).Select(ch => new DataSample
                {
                    LoggingSessionID = id,
                    DeviceName = SeedDeviceName,
                    DeviceSerialNo = SeedSerial,
                    ChannelName = ch < 2 ? $"AI{ch}" : $"DIO{ch - 2}",
                    Type = ch < 2 ? ChannelType.Analog : ChannelType.Digital,
                    Color = "#FFE53935",
                    Value = ch < 2 ? i * 0.01 : i / ch % 2,
                    TimestampTicks = start.AddMinutes(id).AddSeconds(i).Ticks,
                }))
                .ToList();
            db.Sessions.Add(NewSession(id, start.AddMinutes(id), $"{digital} digital channels", samples.Count));
            db.SessionDeviceMetadata.Add(NewMetadata(id));
            db.SaveChanges();
            db.BulkInsert(samples);
            seeded += samples.Count;
        }
        return seeded;
    }

    /// <summary>LOGGED-LEGEND/lane-names: at 1200x700 each digital lane has its name.</summary>
    private static void RunLaneNamesCheck(Window main, DaqifiViewModel shell)
    {
        var pass = true;
        var evidence = new List<string>();
        string? firstShot = null;
        main.Width = 1200; main.Height = 700;
        foreach (var (id, digital) in LaneNameSessions)
        {
            var plotting = shell.LoggedData.DisplayLoggingSessionCommand.ExecuteAsync(shell.LoggedData.LoggingSessions.First(s => s.ID == id));
            // Never block: headless, Dispatcher.UIThread is this thread, and the load marshals onto it.
            PumpUntil(() => plotting.IsCompleted, TimeSpan.FromMinutes(1));
            PumpUntil(() => !shell.DbLogger.IsRefiningData, TimeSpan.FromSeconds(30));
            PumpFor(TimeSpan.FromMilliseconds(400));
            var shot = Capture(main, $"t1-logged-lanes-{digital}");
            firstShot ??= shot;
            var model = shell.DbLogger.PlotModel;
            var axis = model.Axes.OfType<DigitalLaneAxis>().Single();
            axis.GetTickValues(out var ticks, out _, out _);
            var names = ticks.Select(axis.FormatValue).ToList();
            pass &= names.SequenceEqual(Enumerable.Range(0, digital).Select(i => $"DIO{i}"));
            evidence.Add($"plot {model.PlotArea.Height:F0} px, {names.Count} of {digital} names at {axis.FontSize:F1} px: {string.Join(" ", names)}");
        }
        main.Width = 1440; main.Height = 900;
        Pump();
        Step(1, "LOGGED-LEGEND", "lane-names", pass, string.Join(" | ", evidence), firstShot);
    }
}
