using System.Globalization;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// #668 and #670: the live plot, the database, the CSV export and Logged Data all group a session's
/// samples by the channel name each sample carries, and that name was the channel's editable name at
/// the moment the sample arrived. A rename during logging (the NAME box writes on every keystroke)
/// split one input into one column per keystroke, Logged Data stopped the trace at the rename, and an
/// intermediate name equal to another channel's name put this input's readings into that channel's
/// column. Two channels the user gave one name shared one column.
/// </summary>
/// <remarks>
/// <para>
/// Every row runs the whole recording path for real: <see cref="AnalogChannel"/>s on a device
/// wrapper, samples built by the production <see cref="DataSample"/> constructor and published
/// through <c>ActiveSample</c>, a real <see cref="LoggingManager"/> with a real
/// <see cref="DatabaseLogger"/> over a migrated SQLite file and a real <see cref="PlotLogger"/>. The
/// CSV is the file the production exporter writes; Logged Data is the repository the pane reads.
/// </para>
/// </remarks>
public sealed class ChannelRenameDuringLoggingTests : IDisposable
{
    private const string Serial = "SN-668";
    private const string DeviceName = "Nq1";
    private const double Ai0Reading = 1.0;
    private const double Ai1Reading = 5.0;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "rename-" + Guid.NewGuid().ToString("N"));

    private readonly IDbContextFactory<LoggingContext> _contexts;
    private readonly ConnectionManager _connectionManager = new(() => [], _ => { });
    private readonly LoggingManager _manager;
    private readonly DatabaseLogger _writer;
    private readonly PlotLogger _plot;
    private readonly BenchDevice _device;
    private readonly AnalogChannel _ai0;
    private readonly AnalogChannel _ai1;
    private long _ticks = new DateTime(2026, 11, 21, 0, 0, 0, DateTimeKind.Utc).Ticks;

    public ChannelRenameDuringLoggingTests()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        _contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(_contexts, path);
        _manager = new LoggingManager(_contexts, Path.Combine(_directory, "profiles.xml"), _connectionManager)
        {
            CurrentMode = LoggingMode.Stream
        };
        _writer = new DatabaseLogger(_contexts);
        _plot = new PlotLogger(_manager);
        _manager.AddLogger(_plot);

        _device = new BenchDevice { Name = DeviceName, DeviceSerialNo = Serial };
        _ai0 = new AnalogChannel(_device, new CoreAnalogChannel(0)) { Name = "AI0" };
        _ai1 = new AnalogChannel(_device, new CoreAnalogChannel(1)) { Name = "AI1" };
        _device.DataChannels.Add(_ai0);
        _device.DataChannels.Add(_ai1);
    }

    public void Dispose()
    {
        _writer.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>
    /// The issue's reproduction: AI1 renamed to "Temp" one keystroke at a time while logging. The CSV
    /// must keep two data columns, and Logged Data and the live plot must each hold one continuous
    /// AI1 trace with every sample in it.
    /// </summary>
    [Fact]
    public async Task A_rename_during_logging_keeps_one_column_and_one_continuous_trace()
    {
        var session = await Record(() =>
        {
            Frames(20);
            foreach (var text in new[] { "", "T", "Te", "Tem", "Temp" })
            {
                _ai1.Name = text;
                Frames(5);
            }

            Frames(20);
        });
        const int frames = 65;

        var csv = Export(session);
        Assert.Equal(["AI0", "AI1"], csv.Channels);
        Assert.Equal(frames, csv.Rows.Count);
        Assert.All(csv.Rows, row => Assert.Equal(Ai1Reading, row[1]));

        var loggedData = new SessionDataRepository(_contexts, new RecordingAppLogger()).LoadInitialSession(session.ID);
        Assert.Equal(["AI0", "AI1"], loggedData.Channels.Select(c => c.ChannelName));
        Assert.Equal(frames, loggedData.Points[(Serial, "AI1")].Count);

        _plot.DrainPendingSamples();
        Assert.Equal(2, _plot.LoggedPoints.Count);
        Assert.Equal(frames, _plot.LoggedPoints[(Serial, "AI1")].Count);
        Assert.Equal("Temp", _ai1.Name);
    }

    /// <summary>
    /// The worse case from the issue's comment: on the way to "AI0 b", the box holds "AI0", the name
    /// of the other channel. No AI1 reading may land in AI0's column or on AI0's trace.
    /// </summary>
    [Fact]
    public async Task An_intermediate_name_equal_to_another_channel_does_not_put_readings_in_its_column()
    {
        var session = await Record(() =>
        {
            Frames(10);
            foreach (var text in new[] { "A", "AI", "AI0", "AI0 ", "AI0 b" })
            {
                _ai1.Name = text;
                Frames(4);
            }

            Frames(10);
        });

        // The corruption first: whatever else is wrong, AI0's column holds only AI0's readings.
        var csv = Export(session);
        var ai0Column = csv.Channels.ToList().IndexOf("AI0");
        Assert.All(csv.Rows, row => Assert.Equal(Ai0Reading, row[ai0Column]));
        _plot.DrainPendingSamples();
        Assert.All(_plot.LoggedPoints[(Serial, "AI0")], point => Assert.Equal(Ai0Reading, point.Y));

        Assert.Equal(["AI0", "AI1"], csv.Channels);
        Assert.All(csv.Rows, row => Assert.Equal(Ai1Reading, row[1]));
    }

    /// <summary>
    /// #670's data half: two channels the user gave one name, both logging. Their readings must stay in
    /// two columns, each named so the user can tell them apart, and each holding only its own input.
    /// </summary>
    [Fact]
    public async Task Two_channels_with_one_name_log_into_two_columns()
    {
        _ai1.Name = "AI0";

        var session = await Record(() => Frames(30));

        var csv = Export(session);
        Assert.Equal(["AI0", "AI0 (AI1)"], csv.Channels);
        Assert.Equal(30, csv.Rows.Count);
        Assert.All(csv.Rows, row => Assert.Equal(Ai0Reading, row[0]));
        Assert.All(csv.Rows, row => Assert.Equal(Ai1Reading, row[1]));

        _plot.DrainPendingSamples();
        Assert.Equal(2, _plot.LoggedPoints.Count);
        Assert.Equal("AI0", _ai1.Name);
    }

    /// <summary>
    /// The rename is not lost: the session that starts after it records under the new name. A rename
    /// while logging is off works exactly as before.
    /// </summary>
    [Fact]
    public async Task The_next_session_records_under_the_new_name()
    {
        await Record(() =>
        {
            Frames(5);
            _ai1.Name = "Temp";
            Frames(5);
        });

        var second = await Record(() => Frames(5));

        Assert.Equal(["AI0", "Temp"], Export(second).Channels);
    }

    /// <summary>
    /// A user names a channel while the live graph runs and then switches recording on. The recording
    /// has the new name; the live plot goes on with one trace. The names are swapped here, so a sample
    /// that kept its old name would be in the other channel's column.
    /// </summary>
    [Fact]
    public async Task A_rename_during_the_preview_is_in_the_recording_that_starts_after_it()
    {
        _connectionManager.ConnectedDevices.Add(_device);
        LoggingSession second;
        try
        {
            var first = await Record(() =>
            {
                Frames(5);
                _manager.IsPreview = true; // Record off, the stream goes on
                (_ai0.Name, _ai1.Name) = ("AI1", "AI0");
                Frames(5);
                _manager.IsPreview = false; // Record on
                Frames(5);
                _ai1.Name = "Too late";
                Frames(5);
            });
            second = _manager.Session;
            Assert.NotEqual(first.ID, second.ID);
            Assert.Equal(["AI0", "AI1"], Export(first).Channels);
        }
        finally
        {
            _connectionManager.ConnectedDevices.Remove(_device);
        }

        var csv = Export(second);
        Assert.Equal(["AI1 [AI0]", "AI0 [AI1]"], csv.Channels);
        Assert.Equal(10, csv.Rows.Count);
        Assert.All(csv.Rows, row => Assert.Equal([Ai0Reading, Ai1Reading], row));
        using (var context = _contexts.CreateDbContext())
        {
            var stored = Assert.Single(context.SessionDeviceMetadata.Where(m => m.LoggingSessionID == second.ID).ToList());
            Assert.Equal(
                [new RecordedChannel("AI1", "AI0", false), new RecordedChannel("AI0", "AI1", false)],
                stored.ReadChannels());
        }

        _plot.DrainPendingSamples();
        Assert.Equal(2, _plot.LoggedPoints.Count);
        Assert.Equal(20, _plot.LoggedPoints[(Serial, "AI1")].Count);
    }

    /// <summary>A channel the user cleared to no name records under its input's own label.</summary>
    [Fact]
    public async Task A_channel_with_no_name_records_under_its_input_label()
    {
        _ai1.Name = "";

        var session = await Record(() => Frames(5));

        Assert.Equal(["AI0", "AI1"], Export(session).Channels);
    }

    /// <summary>
    /// A channel renamed before the session is headed by its name AND its input in the CSV, from the
    /// channel record the session start stores for each connected device (issue #805).
    /// </summary>
    [Fact]
    public async Task A_renamed_channel_is_exported_under_its_name_and_its_input()
    {
        _ai1.Name = "Light sensor";
        _connectionManager.ConnectedDevices.Add(_device);
        LoggingSession session;
        try
        {
            session = await Record(() => Frames(5));
        }
        finally
        {
            _connectionManager.ConnectedDevices.Remove(_device);
        }

        Assert.Equal(["AI0", "Light sensor [AI1]"], Export(session).Channels);
    }

    /// <summary>
    /// Issue #1038: a renamed channel keeps its hardware place in Logged Data (the series and the
    /// legend) and in the CSV columns. Sorted by name, "Alpha" (AI10) came before "Zeta" (AI2). The
    /// header labels stay as they were: the name, then the input.
    /// </summary>
    [Fact]
    public async Task A_renamed_channel_keeps_its_hardware_place_in_Logged_Data_and_the_CSV()
    {
        var zeta = new AnalogChannel(_device, new CoreAnalogChannel(2)) { Name = "Zeta" };
        var alpha = new AnalogChannel(_device, new CoreAnalogChannel(10)) { Name = "Alpha" };
        _device.DataChannels.Add(zeta);
        _device.DataChannels.Add(alpha);
        _connectionManager.ConnectedDevices.Add(_device);
        LoggingSession session;
        try
        {
            var recorder = new LoggingManagerStreamRecorder(
                () => _manager, () => _contexts, _ => _writer, TimeSpan.FromSeconds(30));
            Assert.Null(recorder.Start([alpha, _ai0, zeta]));
            session = _manager.Session;
            for (var i = 0; i < 3; i++)
            {
                _ticks += TimeSpan.TicksPerMillisecond * 10;
                var timestamp = new DateTime(_ticks, DateTimeKind.Utc);
                foreach (var channel in new[] { alpha, _ai0, zeta })
                {
                    channel.ActiveSample = new DataSample(_device, channel, timestamp, Ai0Reading);
                }

                // The frame's device message ends the frame, as the device sends it (#1037).
                _manager.HandleDeviceMessage(_device, new DeviceMessage { DeviceName = DeviceName });
            }

            var result = await recorder.StopAsync().WaitAsync(TimeSpan.FromSeconds(60));
            Assert.True(result.IsSaved, result.Problem);
        }
        finally
        {
            _connectionManager.ConnectedDevices.Remove(_device);
        }

        string[] hardwareOrder = ["AI0", "Zeta", "Alpha"];
        Assert.Equal(
            hardwareOrder,
            new SessionDataRepository(_contexts, new RecordingAppLogger()).LoadInitialSession(session.ID)
                .Channels.Select(c => c.ChannelName));
        _writer.DisplayLoggingSession(session);
        Assert.Equal(hardwareOrder, _writer.LegendItems.Select(item => item.ChannelName));
        Assert.Equal(["AI0", "Zeta [AI2]", "Alpha [AI10]"], Export(session).Channels);
    }

    /// <summary>
    /// Issue #1003: START and REC save the next session's row on another thread before the run
    /// starts (#871), and the run fixes its names only after that. A scaled channel renamed after the
    /// last run was listed under its old name, so Logged Data and the CSV did not find it and showed
    /// its scaled values in volts. The list must name what the samples carry.
    /// </summary>
    [Fact]
    public async Task A_channel_renamed_between_runs_is_listed_under_the_name_its_samples_carry()
    {
        _ai1.Name = "Probe A";
        _ai1.ScaleExpression = "x * 100";
        _ai1.IsScalingActive = true;
        _connectionManager.ConnectedDevices.Add(_device);
        LoggingSession session;
        try
        {
            await Record(() => Frames(5));
            _ai1.Name = "Probe B";
            await Task.Run(_manager.PrepareApplicationSession);
            session = await Record(() => Frames(5));
        }
        finally
        {
            _connectionManager.ConnectedDevices.Remove(_device);
        }

        AssertListedAsSamplesCarry(session, "Probe B");
    }

    /// <summary>
    /// Issue #1003: a rename while the row is saved, after its names were read. The start must not
    /// take a row whose list names the channel wrongly.
    /// </summary>
    [Fact]
    public async Task A_rename_after_the_row_was_saved_gives_the_start_a_row_of_its_own()
    {
        _ai1.Name = "Probe A";
        _ai1.ScaleExpression = "x * 100";
        _ai1.IsScalingActive = true;
        _connectionManager.ConnectedDevices.Add(_device);
        LoggingSession session;
        try
        {
            await Record(() => Frames(5));
            await Task.Run(_manager.PrepareApplicationSession);
            _ai1.Name = "Probe B";
            session = await Record(() => Frames(5));
        }
        finally
        {
            _connectionManager.ConnectedDevices.Remove(_device);
        }

        AssertListedAsSamplesCarry(session, "Probe B");
        using var context = _contexts.CreateDbContext();
        Assert.Equal(2, context.Sessions.Count()); // the row the start did not take is gone
    }

    /// <summary>
    /// #1276 review: a saved expression that the app refuses now must not record raw values as
    /// scaled. The recording keeps the raw values, and its channel list and CSV say they are volts.
    /// </summary>
    [Theory]
    [InlineData("x**2**3")] // valid in the versions before #1276
    [InlineData("foo(x)")]
    [InlineData("2x")]
    public async Task A_refused_expression_with_scaling_on_records_raw_values_that_are_listed_as_raw(string expression)
    {
        _ai1.ScaleExpression = expression;
        _ai1.IsScalingActive = true;
        _connectionManager.ConnectedDevices.Add(_device);
        LoggingSession session;
        var told = new List<AbstractChannel>();
        AbstractChannel.ScaleResultsRejected += Listen;
        try
        {
            session = await Record(() => Frames(5), prepareFirst: true);
        }
        finally
        {
            AbstractChannel.ScaleResultsRejected -= Listen;
            _connectionManager.ConnectedDevices.Remove(_device);
        }

        Assert.False(ListedAsScaled(session, "AI1"));
        var csv = Export(session); // asserts "(V)" on each column
        Assert.Equal(5, csv.Rows.Count);
        Assert.All(csv.Rows, row => Assert.Equal(Ai1Reading, row[1]));
        Assert.Same(_ai1, Assert.Single(told));
        Assert.Contains("AI1: the app cannot use the scale expression", _ai1.RejectedScaleResultsNotification, StringComparison.Ordinal);

        // The event is static, so it also tells of the channels of other tests that run at the same time.
        void Listen(AbstractChannel channel)
        {
            if (channel == _ai0 || channel == _ai1) { told.Add(channel); }
        }
    }

    /// <summary>
    /// #1276 review: a recording keeps the scaling that it started with, so no change by the user
    /// can put raw and scaled values in one column. The change applies to the next recording.
    /// </summary>
    [Theory]
    [InlineData("x * 100", true, "x*", true, 500, 5)] // half typed
    [InlineData("x * 100", true, "", true, 500, 5)]
    [InlineData("x * 100", true, "x * 10", true, 500, 50)]
    [InlineData("x * 100", true, "x * 100", false, 500, 5)] // SCALING off
    [InlineData("x**2**3", true, "x * 100", true, 5, 500)] // a refused text, corrected
    [InlineData("x * 100", false, "x * 100", true, 5, 500)] // SCALING on
    public async Task A_recording_keeps_the_scaling_it_started_with(
        string before, bool onBefore, string after, bool onAfter, double during, double next)
    {
        _ai1.ScaleExpression = before;
        _ai1.IsScalingActive = onBefore;
        _connectionManager.ConnectedDevices.Add(_device);
        LoggingSession first, second;
        try
        {
            first = await Record(() =>
            {
                Frames(3);
                Assert.True(_ai1.IsScalingLocked);
                _ai1.ScaleExpression = after;
                _ai1.IsScalingActive = onAfter;
                Frames(4);
            });
            Assert.False(_ai1.IsScalingLocked);
            second = await Record(() => Frames(5));
        }
        finally
        {
            _connectionManager.ConnectedDevices.Remove(_device);
        }

        Assert.Equal(Enumerable.Repeat(during, 7), Values(first, "AI1"));
        Assert.Equal(during != Ai1Reading, ListedAsScaled(first, "AI1"));
        Assert.Equal(Enumerable.Repeat(next, 5), Values(second, "AI1"));
        Assert.Equal(next != Ai1Reading, ListedAsScaled(second, "AI1"));
    }

    /// <summary>
    /// The CSV header and the values agree for the two transitions of the review: a refused text
    /// corrected during the recording, and SCALING switched off during it.
    /// </summary>
    [Theory]
    [InlineData("x**2**3", "x * 100", true, "AI1 (V)", 5)]
    [InlineData("x * 100", "x * 100", false, "AI1", 500)]
    public async Task The_CSV_header_and_values_agree_after_a_scaling_change_during_a_recording(
        string before, string after, bool onAfter, string header, double value)
    {
        _ai1.ScaleExpression = before;
        _ai1.IsScalingActive = true;
        _connectionManager.ConnectedDevices.Add(_device);
        LoggingSession session;
        try
        {
            session = await Record(() =>
            {
                Frames(2);
                _ai1.ScaleExpression = after;
                _ai1.IsScalingActive = onAfter;
                Frames(2);
            });
        }
        finally
        {
            _connectionManager.ConnectedDevices.Remove(_device);
        }

        var path = Path.Combine(_directory, $"scaling-{Guid.NewGuid():N}.csv");
        Assert.True(new OptimizedLoggingSessionExporter(_contexts).ExportLoggingSession(
            session, path, exportRelativeTime: false, new Progress<int>(), CancellationToken.None, 0, 1));
        var lines = File.ReadAllLines(path).Where(line => line.Length > 0).ToList();
        Assert.EndsWith($",AI0 (V),{header}", lines[0], StringComparison.Ordinal);
        Assert.Equal(
            Enumerable.Repeat(value, 4),
            lines.Skip(1).Select(line => double.Parse(line.Split(',')[^1], CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// A new channel object of a recorded input, as a reconnect makes, joins the open recording with
    /// other settings: it takes the scaling that the recording holds.
    /// </summary>
    [Theory]
    [InlineData(true, 500)]
    [InlineData(false, 5)]
    public async Task A_channel_that_joins_an_open_recording_takes_the_scaling_it_holds(bool scaled, double expected)
    {
        _ai1.ScaleExpression = "x * 100";
        _ai1.IsScalingActive = scaled;
        var again = new AnalogChannel(_device, new CoreAnalogChannel(1))
        {
            Name = "AI1", ScaleExpression = "x * 7", IsScalingActive = !scaled
        };

        var session = await Record(() =>
        {
            Frames(2);
            _manager.SubscribeReplacingStale(again);
            Assert.True(again.IsScalingLocked);
            _ticks += TimeSpan.TicksPerMillisecond * 10;
            again.ActiveSample = new DataSample(_device, again, new DateTime(_ticks, DateTimeKind.Utc), Ai1Reading);
            _manager.HandleDeviceMessage(_device, new DeviceMessage { DeviceName = DeviceName });
        });

        Assert.Equal(Enumerable.Repeat(expected, 3), Values(session, "AI1"));
        Assert.False(again.IsScalingLocked);
    }

    /// <summary>The scaling changes after the start's row was saved: the start saves its own row.</summary>
    [Fact]
    public async Task A_row_saved_before_the_expression_was_refused_is_not_used()
    {
        _ai1.ScaleExpression = "x * 100";
        _ai1.IsScalingActive = true;
        _connectionManager.ConnectedDevices.Add(_device);
        LoggingSession session;
        try
        {
            await Task.Run(_manager.PrepareApplicationSession);
            _ai1.ScaleExpression = "foo(x)";
            session = await Record(() => Frames(5));
        }
        finally
        {
            _connectionManager.ConnectedDevices.Remove(_device);
        }

        Assert.Equal(5, Values(session, "AI1").Count);
        Assert.False(ListedAsScaled(session, "AI1"));
    }

    private bool ListedAsScaled(LoggingSession session, string channel)
    {
        using var context = _contexts.CreateDbContext();
        var stored = Assert.Single(context.SessionDeviceMetadata.Where(m => m.LoggingSessionID == session.ID).ToList());
        return Assert.Single(stored.ReadChannels(), c => c.Name == channel).Scaled;
    }

    private List<double> Values(LoggingSession session, string channel)
    {
        using var context = _contexts.CreateDbContext();
        return context.Samples.Where(s => s.LoggingSessionID == session.ID && s.ChannelName == channel)
            .OrderBy(s => s.TimestampTicks).Select(s => s.Value).ToList();
    }

    /// <summary>
    /// The channel list of <paramref name="session"/> names AI1 as its samples do, so the CSV header
    /// and the Logged Data legend know it is scaled and show no unit, not "V".
    /// </summary>
    private void AssertListedAsSamplesCarry(LoggingSession session, string ai1Name)
    {
        using (var context = _contexts.CreateDbContext())
        {
            Assert.Equal(
                [ai1Name, "AI0"],
                context.Samples.Where(s => s.LoggingSessionID == session.ID)
                    .Select(s => s.ChannelName).Distinct().OrderByDescending(n => n).ToList());
            var stored = Assert.Single(context.SessionDeviceMetadata.Where(m => m.LoggingSessionID == session.ID).ToList());
            Assert.Equal(
                [new RecordedChannel("AI0", "AI0", false), new RecordedChannel(ai1Name, "AI1", true)],
                stored.ReadChannels());
        }

        var path = Path.Combine(_directory, $"session-{session.ID}-{Guid.NewGuid():N}.csv");
        Assert.True(new OptimizedLoggingSessionExporter(_contexts).ExportLoggingSession(
            session, path, exportRelativeTime: false, new Progress<int>(), CancellationToken.None, 0, 1));
        Assert.EndsWith($",AI0 (V),{ai1Name} [AI1]", File.ReadLines(path).First(), StringComparison.Ordinal);

        _writer.DisplayLoggingSession(session);
        Assert.Null(Assert.Single(_writer.LegendItems, item => item.ChannelName == ai1Name).Unit);
    }

    /// <summary>
    /// Issue #836 review: a board whose stored name is not its part number (a WiFi host name) and
    /// that has a friendly name keeps the label the live screens showed, after it disconnects and
    /// the session is opened again. The session start stores the label
    /// (<see cref="SessionDeviceMetadata.DeviceLabel"/>); the stored host name alone would give
    /// "DAQiFi-95AC N-668".
    /// </summary>
    [Fact]
    public async Task A_recording_keeps_the_live_label_of_its_board_after_a_disconnect()
    {
        _device.Name = "DAQiFi-95AC";
        _device.FriendlyName = "Kiln rig";
        var liveLabel = _device.ShortLabel;
        _connectionManager.ConnectedDevices.Add(_device);
        LoggingSession session;
        try
        {
            session = await Record(() => Frames(5));
        }
        finally
        {
            _connectionManager.ConnectedDevices.Remove(_device);
        }

        using (var context = _contexts.CreateDbContext())
        {
            var stored = Assert.Single(context.SessionDeviceMetadata.Where(m => m.LoggingSessionID == session.ID).ToList());
            Assert.Equal("Kiln rig", stored.DeviceLabel);
            Assert.Equal("DAQiFi-95AC", stored.DeviceName);
        }

        _device.FriendlyName = "Renamed later";
        _writer.DisplayLoggingSession(session);

        Assert.Equal("Kiln rig", liveLabel);
        Assert.Equal("Kiln rig", Assert.Single(_writer.DeviceLegendGroups).DeviceLabel);
        Assert.NotEmpty(_writer.LegendItems);
        Assert.All(_writer.LegendItems, item => Assert.Equal("Kiln rig", item.DeviceLabel));
    }

    /// <summary>
    /// Issue #994: a recording stores the device name once, in the session's device row, and not on
    /// each sample. Logged Data still shows it, and each sample still stores its colour.
    /// </summary>
    [Fact]
    public async Task A_recording_stores_the_device_name_once_and_Logged_Data_still_shows_it()
    {
        Assert.NotNull(_ai0.ChannelColorText);
        Assert.NotNull(_ai1.ChannelColorText);
        _connectionManager.ConnectedDevices.Add(_device);
        LoggingSession session;
        try
        {
            session = await Record(() => Frames(5));
        }
        finally
        {
            _connectionManager.ConnectedDevices.Remove(_device);
        }

        using (var context = _contexts.CreateDbContext())
        {
            var rows = context.Samples.Where(s => s.LoggingSessionID == session.ID).ToList();
            Assert.Equal(10, rows.Count);
            Assert.All(rows, row => Assert.Equal((string.Empty, Serial), (row.DeviceName, row.DeviceSerialNo)));
            Assert.All(rows, row => Assert.Equal(
                row.ChannelName == "AI0" ? _ai0.ChannelColorText : _ai1.ChannelColorText, row.Color));

            var stored = Assert.Single(context.SessionDeviceMetadata.Where(m => m.LoggingSessionID == session.ID).ToList());
            Assert.Equal(DeviceName, stored.DeviceName);
        }

        var loggedData = new SessionDataRepository(_contexts, new RecordingAppLogger()).LoadInitialSession(session.ID);
        Assert.Equal(
            [("AI0", _ai0.ChannelColorText, DeviceName), ("AI1", _ai1.ChannelColorText, DeviceName)],
            loggedData.Channels.Select(c => (c.ChannelName, (string?)c.Color, c.DeviceName)));
    }

    /// <summary>
    /// #994 review: the desktop saves the next session's row (and its channel list) before the start
    /// fixes the recorded names (<see cref="LoggingManager.PrepareApplicationSession"/>), so after a
    /// rename between runs the list names the channel by its earlier name (#1003). The trace of the
    /// second run must keep its colour and its device name in Logged Data all the same.
    /// </summary>
    [Fact]
    public async Task A_rename_between_runs_keeps_the_colour_and_device_name_of_the_second_session()
    {
        _ai1.Name = "Probe A";
        _connectionManager.ConnectedDevices.Add(_device);
        LoggingSession second;
        try
        {
            await Record(() => Frames(3));
            _ai1.Name = "Probe B";
            second = await Record(() => Frames(3), prepareFirst: true);
        }
        finally
        {
            _connectionManager.ConnectedDevices.Remove(_device);
        }

        var loggedData = new SessionDataRepository(_contexts, new RecordingAppLogger()).LoadInitialSession(second.ID);
        var probe = Assert.Single(loggedData.Channels, c => c.ChannelName == "Probe B");
        Assert.Equal(_ai1.ChannelColorText, probe.Color);
        Assert.Equal(DeviceName, probe.DeviceName);
    }

    /// <summary>
    /// #677 / #938 review: Logged Data trusts a session's channel list, so the list must name a board
    /// with a blank serial too, under the blank serial its samples carry.
    /// </summary>
    [Fact]
    public async Task A_board_with_a_blank_serial_gets_its_channel_list()
    {
        var blank = new BenchDevice { Name = DeviceName, DeviceSerialNo = string.Empty };
        var ai0 = new AnalogChannel(blank, new CoreAnalogChannel(0)) { Name = "AI0" };
        blank.DataChannels.Add(ai0);
        _connectionManager.ConnectedDevices.Add(blank);
        LoggingSession session;
        try
        {
            var recorder = new LoggingManagerStreamRecorder(
                () => _manager, () => _contexts, _ => _writer, TimeSpan.FromSeconds(30));
            Assert.Null(recorder.Start([ai0]));
            session = _manager.Session;
            ai0.ActiveSample = new DataSample(blank, ai0, new DateTime(_ticks, DateTimeKind.Utc), Ai0Reading);
            _manager.HandleDeviceMessage(blank, new DeviceMessage { DeviceName = DeviceName });
            var result = await recorder.StopAsync().WaitAsync(TimeSpan.FromSeconds(60));
            Assert.True(result.IsSaved, result.Problem);
        }
        finally
        {
            _connectionManager.ConnectedDevices.Remove(blank);
        }

        using var context = _contexts.CreateDbContext();
        var stored = Assert.Single(context.SessionDeviceMetadata.Where(m => m.LoggingSessionID == session.ID).ToList());
        Assert.Equal(string.Empty, stored.DeviceSerialNo);
        Assert.Equal(["AI0"], stored.ReadChannels().Select(c => c.Name));
        Assert.Equal(
            [string.Empty],
            context.Samples.Where(s => s.LoggingSessionID == session.ID).Select(s => s.DeviceSerialNo).Distinct().ToList());
    }

    // ---- helpers -------------------------------------------------------------------------------

    /// <summary>A wrapper with no transport. Nothing here reads what it would send.</summary>
    private sealed class BenchDevice : AbstractStreamingDevice
    {
        public override ConnectionType ConnectionType => ConnectionType.Usb;

        protected override void SendMessage(IOutboundMessage<string> message)
        {
        }
    }

    /// <summary>
    /// One logging session over AI0 and AI1, started and stopped the way the phone's recorder does it,
    /// which waits until the writer has committed every sample.
    /// </summary>
    private async Task<LoggingSession> Record(Action duringSession, bool prepareFirst = false)
    {
        var recorder = new LoggingManagerStreamRecorder(
            () => _manager, () => _contexts, _ => _writer, TimeSpan.FromSeconds(30));
        if (prepareFirst)
        {
            // The desktop's order: the session row is saved before the start (#871).
            _manager.PrepareApplicationSession();
        }

        Assert.Null(recorder.Start([_ai0, _ai1]));
        var session = _manager.Session;

        duringSession();

        var result = await recorder.StopAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(result.IsSaved, result.Problem);
        return session;
    }

    /// <summary>
    /// <paramref name="count"/> stream frames at 100 Hz, each one sample of AI0 and one of AI1 at the
    /// same timestamp, through the production publish path.
    /// </summary>
    private void Frames(int count)
    {
        for (var i = 0; i < count; i++)
        {
            _ticks += TimeSpan.TicksPerMillisecond * 10;
            var timestamp = new DateTime(_ticks, DateTimeKind.Utc);
            _ai0.ActiveSample = new DataSample(_device, _ai0, timestamp, Ai0Reading);
            _ai1.ActiveSample = new DataSample(_device, _ai1, timestamp, Ai1Reading);
            // The frame's device message ends the frame, as the device sends it (#1037).
            _manager.HandleDeviceMessage(_device, new DeviceMessage { DeviceName = DeviceName });
        }
    }

    private sealed record Csv(IReadOnlyList<string> Channels, IReadOnlyList<double?[]> Rows);

    /// <summary>
    /// Exports <paramref name="session"/> with the production exporter and reads the file back: the
    /// channel name of each data column, and each row's cells (null where the cell is empty).
    /// </summary>
    private Csv Export(LoggingSession session)
    {
        var path = Path.Combine(_directory, $"session-{session.ID}-{Guid.NewGuid():N}.csv");
        Assert.True(new OptimizedLoggingSessionExporter(_contexts).ExportLoggingSession(
            session, path, exportRelativeTime: false, new Progress<int>(), CancellationToken.None, 0, 1));

        // No name used here contains a comma or a quote, so a split is a full parse once a field the
        // writer quoted (a name with a trailing space, for example) is unquoted.
        // One device and analog channels only, so each data header is "<name> (V)" (issue #805).
        var lines = File.ReadAllLines(path).Where(line => line.Length > 0).ToList();
        const string unit = " (V)";
        var channels = lines[0].Split(',').Skip(1)
            .Select(column =>
            {
                var unquoted = column.Length >= 2 && column[0] == '"' && column[^1] == '"' ? column[1..^1] : column;
                Assert.EndsWith(unit, unquoted, StringComparison.Ordinal);
                return unquoted[..^unit.Length];
            })
            .ToList();
        var rows = lines.Skip(1)
            .Select(line => line.Split(',').Skip(1)
                .Select(cell => cell.Length == 0
                    ? (double?)null
                    : double.Parse(cell, NumberStyles.Float, CultureInfo.InvariantCulture))
                .ToArray())
            .ToList();
        return new Csv(channels, rows);
    }
}
