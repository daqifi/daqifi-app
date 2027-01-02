using System.Diagnostics;
using System.Globalization;
using System.Text;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// The board has one stream and one set of channels for all its connections. A start while another
/// program streams took the stream away from that program, and its AI5 was recorded here as AI0
/// (measured on an Nq1, firmware 3.10.0). So a start asks the board first.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class StartAsksWhoStreamsTests : IDisposable
{
    /// <summary>Only a guard against a hang. No assertion depends on it.</summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private const string StreamQuery = "SYSTem:StreamData?";
    private const string InterfaceQuery = "SYSTem:STReam:INTerface?";
    private const string PowerQuery = "SYSTem:POWer:STATe?";
    private const string OnlyAi0 = "1";
    private const string OnlyAi5 = "32";

    private readonly List<Bench> _benches = [];

    public StartAsksWhoStreamsTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        LoggingManager.Instance.Active = false;
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
    }

    public void Dispose()
    {
        LoggingManager.Instance.Active = false;
        foreach (var bench in _benches) { bench.Dispose(); }
    }

    /// <summary>Interface 0 is USB, 1 is WiFi, 2 is the SD card and 3 is USB with the SD card.</summary>
    [Theory]
    [InlineData(ConnectionType.Wifi, 0)]
    [InlineData(ConnectionType.Wifi, 2)]
    [InlineData(ConnectionType.Usb, 1)]
    [InlineData(ConnectionType.Usb, 2)]
    [InlineData(ConnectionType.Usb, 3)]
    public void A_start_leaves_the_stream_of_another_program_alone(ConnectionType connection, int theirInterface)
    {
        var bench = NewBench(connection);
        bench.Board.AnotherProgramStreams(theirInterface, OnlyAi5);

        var refusal = Assert.Throws<CaptureStartBlockedException>(bench.Device.InitializeStreaming);

        Assert.Contains("probably for another program", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("disconnect it here and connect it again", refusal.Message, StringComparison.Ordinal);
        Assert.False(bench.Device.IsStreaming);

        // The end of the run and the disconnect must not end that stream either.
        bench.Device.StopStreaming();
        Assert.Equal([StreamQuery, InterfaceQuery], bench.CommandsUntilNow());
        bench.Device.Disconnect();
        Assert.True(bench.Board.Streams);
        Assert.Equal(OnlyAi5, bench.Board.Channels);
    }

    [Theory]
    [InlineData(ConnectionType.Wifi, 1)]
    [InlineData(ConnectionType.Usb, 0)]
    public void A_stream_that_was_left_on_this_link_is_stopped_before_the_start(ConnectionType connection, int ownInterface)
    {
        var bench = NewBench(connection);
        bench.Board.AnotherProgramStreams(ownInterface, OnlyAi5);

        bench.Device.InitializeStreaming();

        Assert.True(bench.Device.IsStreaming);
        Assert.Equal([bench.Board.OwnStart(OnlyAi0)], bench.EachStart(1));
    }

    /// <summary>
    /// The board refused AI0 while the other program streamed, and keeps the channels, the
    /// target and the format of that program when it has ended. Over USB, a target that was left on
    /// WiFi sent the samples to the other program (review of PR #1609).
    /// </summary>
    [Theory]
    [InlineData(ConnectionType.Wifi, 0)]
    [InlineData(ConnectionType.Usb, 1)]
    [InlineData(ConnectionType.Usb, 2)]
    public void A_start_after_the_other_program_ended_has_the_settings_of_this_app(ConnectionType connection, int theirInterface)
    {
        var bench = NewBench(connection);
        bench.Board.AnotherProgramStreams(theirInterface, OnlyAi5);
        bench.Board.OtherProgramStops();

        bench.Device.InitializeStreaming();

        Assert.True(bench.Device.IsStreaming);
        Assert.Equal([bench.Board.OwnStart(OnlyAi0)], bench.EachStart(1));
    }

    /// <summary>
    /// The start waits about 1 s for a board in standby to wake. Another program can start in that time,
    /// so the answer from before the wait does not count (review of PR #1644).
    /// </summary>
    [Theory]
    [InlineData(ConnectionType.Wifi, 0)]
    [InlineData(ConnectionType.Usb, 1)]
    [InlineData(ConnectionType.Usb, 2)]
    public void A_start_leaves_a_stream_alone_that_began_while_the_board_woke(ConnectionType connection, int theirInterface)
    {
        var bench = NewBench(connection);
        bench.Board.IsInStandby(answers: 3, onAwake: () => bench.Board.AnotherProgramStreams(theirInterface, OnlyAi5));

        var refusal = Assert.Throws<CaptureStartBlockedException>(bench.Device.InitializeStreaming);

        Assert.Contains("probably for another program", refusal.Message, StringComparison.Ordinal);
        Assert.False(bench.Device.IsStreaming);
        Assert.Equal(
            [StreamQuery, PowerQuery, ScpiMessageProducer.TurnDeviceOn.Data, PowerQuery, PowerQuery, PowerQuery, StreamQuery, InterfaceQuery],
            bench.CommandsUntilNow());
        Assert.True(bench.Board.Streams);
        Assert.Equal(OnlyAi5, bench.Board.Channels);
    }

    /// <summary>With no answer during the wake, nobody knows whose the board is now.</summary>
    [Fact]
    public void A_board_that_stops_answering_while_it_wakes_is_not_started()
    {
        var bench = NewBench(ConnectionType.Usb);
        bench.Board.IsInStandby(answers: 2, onAwake: () => bench.Board.IsMute = true);

        var refusal = Assert.Throws<CaptureStartBlockedException>(bench.Device.InitializeStreaming);

        Assert.Contains("did not say whether another program uses it", refusal.Message, StringComparison.Ordinal);
        var commands = bench.CommandsUntilNow();
        Assert.Equal([StreamQuery, PowerQuery, ScpiMessageProducer.TurnDeviceOn.Data, PowerQuery], commands.Take(4));
        Assert.DoesNotContain(commands, IsStartOrStop);
    }

    /// <summary>One lost answer needs no new connection, so the message says to start again first.</summary>
    [Fact]
    public void After_one_lost_answer_the_next_start_works()
    {
        var bench = NewBench(ConnectionType.Wifi);
        bench.Board.IsMute = true;
        var refusal = Assert.Throws<CaptureStartBlockedException>(bench.Device.InitializeStreaming);
        Assert.Contains("did not start it. Start again. If that fails too", refusal.Message, StringComparison.Ordinal);

        bench.Board.IsMute = false;
        bench.Device.InitializeStreaming();

        Assert.True(bench.Device.IsStreaming);
        Assert.Single(bench.EachStart(1));
        Assert.True(bench.Board.Streams);
    }

    /// <summary>When the board answers again, the next start says what the board said.</summary>
    [Fact]
    public void A_board_that_does_not_answer_is_not_started()
    {
        var bench = NewBench(ConnectionType.Wifi);
        bench.Board.AnotherProgramStreams(0, OnlyAi5);
        bench.Board.IsMute = true;

        var refusal = Assert.Throws<CaptureStartBlockedException>(bench.Device.InitializeStreaming);
        Assert.Contains("did not say whether another program uses it", refusal.Message, StringComparison.Ordinal);
        bench.Board.IsMute = false;
        refusal = Assert.Throws<CaptureStartBlockedException>(bench.Device.InitializeStreaming);
        Assert.Contains("probably for another program", refusal.Message, StringComparison.Ordinal);

        Assert.DoesNotContain(bench.CommandsUntilNow(), IsStartOrStop);
        Assert.True(bench.Board.Streams);
    }

    [Fact]
    public async Task A_disconnect_during_the_question_ends_the_start()
    {
        var bench = NewBench(ConnectionType.Wifi);
        bench.Board.IsMute = true;
        var start = Task.Run(() => Record.Exception(bench.Device.InitializeStreaming));
        bench.WaitFor("*IDN?");

        await Task.Run(bench.Device.Disconnect).WaitAsync(HangGuard);

        Assert.IsType<DeviceNotConnectedException>(await start.WaitAsync(HangGuard));
        Assert.False(bench.Device.IsStreaming);
        Assert.DoesNotContain(bench.CommandsSoFar, IsStartOrStop);
    }

    /// <summary>The devices that are free record. The user reads which device does not, and why.</summary>
    [Fact]
    public void With_two_devices_the_free_one_starts()
    {
        var used = NewBench(ConnectionType.Wifi);
        var free = NewBench(ConnectionType.Usb);
        used.Board.AnotherProgramStreams(0, OnlyAi5);

        var start = LoggingFleet.Start([used.Device, free.Device], DeviceMode.StreamToApp, AppLogger.Instance);

        Assert.Equal([free.Device], start.Succeeded);
        Assert.Contains("probably for another program", start.RefusalSummary, StringComparison.Ordinal);
        Assert.Equal([free.Board.OwnStart(OnlyAi0)], free.EachStart(1));
        LoggingFleet.Stop([used.Device, free.Device], AppLogger.Instance);
        Assert.DoesNotContain(used.CommandsUntilNow(), IsStartOrStop);
    }

    /// <summary>
    /// A ready device waits for the others, and another program can take it in that time. Its answer from before the wait
    /// does not count (review of PR #1778). The wait ends when the other device is ready, or without it.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    public void A_start_leaves_a_stream_alone_that_began_while_it_waited_for_another_device(int theirInterface, bool otherIsSilent)
    {
        var bench = NewBench(ConnectionType.Usb);

        var refusal = StartWhileAnotherDevicePrepares(
            bench, () => bench.Board.AnotherProgramStreams(theirInterface, OnlyAi5), otherIsSilent);

        Assert.Contains("probably for another program", Assert.IsType<CaptureStartBlockedException>(refusal).Message, StringComparison.Ordinal);
        Assert.False(bench.Device.IsStreaming);
        Assert.Empty(bench.Board.EachStart);
        Assert.Equal([StreamQuery, InterfaceQuery], bench.CommandsUntilNow().TakeLast(2));
        Assert.True(bench.Board.Streams);
        Assert.Equal(OnlyAi5, bench.Board.Channels);
    }

    [Fact]
    public void A_start_is_refused_when_the_board_gives_no_answer_after_the_wait()
    {
        var bench = NewBench(ConnectionType.Usb);

        var refusal = StartWhileAnotherDevicePrepares(bench, () => bench.Board.IsMute = true);

        Assert.Contains("did not say whether another program uses it", Assert.IsType<CaptureStartBlockedException>(refusal).Message, StringComparison.Ordinal);
        Assert.DoesNotContain(bench.CommandsUntilNow(), IsStartOrStop);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void A_start_after_a_wait_has_the_settings_of_this_app(int theirInterface)
    {
        var bench = NewBench(ConnectionType.Usb);

        var refusal = StartWhileAnotherDevicePrepares(bench, () =>
        {
            bench.Board.AnotherProgramStreams(theirInterface, OnlyAi5);
            bench.Board.OtherProgramStops();
        });

        Assert.Null(refusal);
        Assert.Equal([bench.Board.OwnStart(OnlyAi0)], bench.EachStart(1));
    }

    /// <summary>
    /// The other device still prepares its own start then, and that must not hold up this one: another program can take the
    /// board in each wait after the answer (review of PR #1778).
    /// </summary>
    [Fact]
    public void After_the_wait_the_answer_and_the_settings_lead_straight_into_the_start()
    {
        var bench = NewBench(ConnectionType.Usb);
        var waits = 0;
        var commandsAtTheWait = 0;

        bench.Device.InitializeStreaming(() =>
        {
            waits++;
            commandsAtTheWait = bench.CommandsUntilNow().Count;
            return true;
        });

        Assert.Equal(1, waits);
        var after = bench.CommandsUntilNow().Skip(commandsAtTheWait).ToList();
        Assert.Equal(StreamQuery, after[0]);
        Assert.StartsWith("SYSTem:StartStreamData", after[^1], StringComparison.Ordinal);
        Assert.DoesNotContain(after.Skip(1), command => command.Contains('?', StringComparison.Ordinal));
    }

    /// <summary>Starts the device together with one that gets ready after <paramref name="meanwhile"/>, or not before the first one ended.</summary>
    private static Exception? StartWhileAnotherDevicePrepares(Bench bench, Action meanwhile, bool otherIsSilent = false)
    {
        using var isReady = new ManualResetEventSlim();
        using var hasEnded = new ManualResetEventSlim();
        return StartTogether.Run([true, false], (isBench, waitForOthers) =>
        {
            if (!isBench)
            {
                Assert.True(isReady.Wait(HangGuard));
                meanwhile();
                if (otherIsSilent) { Assert.True(hasEnded.Wait(HangGuard)); }
                waitForOthers();
                return;
            }

            try
            {
                bench.Device.InitializeStreaming(() =>
                {
                    isReady.Set();
                    return waitForOthers();
                });
            }
            finally { hasEnded.Set(); }
        })[0];
    }

    [Fact]
    public void REC_on_the_computer_goes_off_and_leaves_no_recording()
    {
        var bench = NewBench(ConnectionType.Usb);
        bench.Board.AnotherProgramStreams(1, OnlyAi5);
        using var shell = new DaqifiViewModel(new NullDialogService());
        shell.ConnectedDevices.Add(bench.Device);
        var recordings = SavedRecordings();

        shell.IsRecording = true;

        Assert.False(shell.IsRecording);
        Assert.False(shell.IsLogging);
        Assert.Equal(recordings, SavedRecordings());
        Assert.Contains(shell.NotificationList,
            notice => notice.Message.Contains("probably for another program", StringComparison.Ordinal));
        Assert.DoesNotContain(bench.CommandsUntilNow(), IsStartOrStop);
    }

    [Fact]
    public void Start_on_the_phone_says_why_it_did_not_start()
    {
        var bench = NewBench(ConnectionType.Wifi);
        bench.Board.AnotherProgramStreams(0, OnlyAi5);
        using var shell = new MobileShellViewModel
        {
            StreamingFrequencyMemory = TestSettings.Private(),
            ChannelSets = new(),
            PostToUiThread = action => action(),
        };
        bench.Device.AdoptInto(shell);

        shell.StreamToggleCommand.Execute(null);

        Assert.False(shell.IsStreaming);
        Assert.False(shell.IsRecording);
        Assert.StartsWith("Could not start the stream. The device already streams", shell.Status, StringComparison.Ordinal);
        Assert.DoesNotContain(bench.CommandsUntilNow(), IsStartOrStop);
    }

    /// <summary>The board puts the refusal into its error queue and sends nothing, so a recording ran that never got a sample.</summary>
    [Fact]
    public void REC_goes_off_and_leaves_no_recording_when_the_board_does_not_take_the_start()
    {
        using var waits = new FirstFrameWait(100);
        var bench = NewBench(ConnectionType.Usb);
        bench.Board.RefusesStart = true;
        using var shell = new DaqifiViewModel(new NullDialogService());
        shell.ConnectedDevices.Add(bench.Device);
        var recordings = SavedRecordings();

        shell.IsRecording = true;

        Assert.False(shell.IsRecording);
        Assert.False(shell.IsLogging);
        Assert.False(bench.Device.IsStreaming);
        Assert.Equal(recordings, SavedRecordings());
        Assert.Contains(shell.NotificationList,
            notice => notice.Message.Contains(AbstractStreamingDevice.StartNotTaken, StringComparison.Ordinal));
        Assert.False(bench.Board.HasError, "the refusal is still in the error queue");
    }

    [Fact]
    public void Start_on_the_phone_says_that_the_board_did_not_take_it()
    {
        using var waits = new FirstFrameWait(100);
        var bench = NewBench(ConnectionType.Wifi);
        bench.Board.RefusesStart = true;
        using var shell = new MobileShellViewModel
        {
            StreamingFrequencyMemory = TestSettings.Private(),
            ChannelSets = new(),
            PostToUiThread = action => action(),
        };
        bench.Device.AdoptInto(shell);

        shell.StreamToggleCommand.Execute(null);

        Assert.False(shell.IsStreaming);
        Assert.Equal("Could not start the stream. " + AbstractStreamingDevice.StartNotTaken, shell.Status);
    }

    /// <summary>A question takes the frames that come at the same time, so a start that works asks nothing.</summary>
    [Fact]
    public async Task The_first_frame_ends_the_start_without_a_question()
    {
        using var waits = new FirstFrameWait(60_000);
        var bench = NewBench(ConnectionType.Usb);
        bench.ListensToFrames();
        var frame = Task.Run(() =>
        {
            // Core writes on its own thread, later than the device says that it streams.
            bench.EachStart(1);
            bench.Board.SendsFrames();
        });

        bench.Device.InitializeStreaming();

        await frame;
        Assert.True(bench.Device.IsStreaming);
        Assert.StartsWith("SYSTem:StartStreamData", bench.CommandsUntilNow()[^1], StringComparison.Ordinal);
    }

    /// <summary>A board with no input on has nothing to send, so the missing frame means nothing.</summary>
    [Fact]
    public void A_board_with_no_input_on_is_not_asked()
    {
        using var waits = new FirstFrameWait(1);
        var bench = NewBench(ConnectionType.Usb);
        foreach (var channel in bench.Device.DataChannels.Where(channel => channel.IsActive).ToList()) { bench.Device.RemoveChannel(channel); }

        bench.Device.InitializeStreaming();

        Assert.True(bench.Device.IsStreaming);
        Assert.StartsWith("SYSTem:StartStreamData", bench.CommandsUntilNow()[^1], StringComparison.Ordinal);
    }

    /// <summary>A start with no clear "no" goes on, and the warning about a silent device speaks for it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_start_goes_on_when_the_board_streams_but_no_frame_comes(bool isMute)
    {
        using var waits = new FirstFrameWait(100);
        var bench = NewBench(ConnectionType.Usb);
        bench.Board.IsMuteAfterStart = isMute;

        bench.Device.InitializeStreaming();

        Assert.True(bench.Device.IsStreaming);
        Assert.Equal(StreamQuery, bench.CommandsSoFar[^1]);
    }

    private sealed class FirstFrameWait : IDisposable
    {
        private readonly TimeSpan? _before = AbstractStreamingDevice.FirstFrameLimit;

        public FirstFrameWait(int milliseconds) => AbstractStreamingDevice.FirstFrameLimit = TimeSpan.FromMilliseconds(milliseconds);

        public void Dispose() => AbstractStreamingDevice.FirstFrameLimit = _before;
    }

    private static int SavedRecordings()
    {
        using var context = Daqifi.Desktop.App.ServiceProvider!
            .GetRequiredService<IDbContextFactory<LoggingContext>>().CreateDbContext();
        return context.Sessions.Count();
    }

    private static bool IsStartOrStop(string command) =>
        command.StartsWith("SYSTem:StartStreamData", StringComparison.OrdinalIgnoreCase)
        || command.StartsWith("SYSTem:StopStreamData", StringComparison.OrdinalIgnoreCase);

    private Bench NewBench(ConnectionType connection)
    {
        var bench = new Bench(connection);
        _benches.Add(bench);
        return bench;
    }

    /// <summary>A board, and the app's device on one of its links with AI0 switched on.</summary>
    private sealed class Bench : IDisposable
    {
        private readonly TestCoreDevice _core;
        private int _markers;
        private int _seen;

        public Bench(ConnectionType connection)
        {
            Board = new SharedBoard(connection);
            _core = new TestCoreDevice("shared board", Board.Transport, NullLogger.Instance);
            _core.Connect();
            _core.InitializeAsync().WaitAsync(HangGuard).GetAwaiter().GetResult();

            Device = new ShellTestDevice($"Shared board {connection}") { Connection = connection };
            Device.AttachCore(_core);
            Device.SyncFromCore(_core);
            Device.AddChannel(Device.DataChannels.First(channel => channel is { Type: ChannelType.Analog, Index: 0 }));
            CommandsUntilNow();
            _seen = Board.Transport.Commands.Count;
        }

        public SharedBoard Board { get; }

        public ShellTestDevice Device { get; }

        /// <summary>Core writes on its own thread, so this waits until a command of the test is on the wire.</summary>
        public List<string> CommandsUntilNow()
        {
            var marker = $"SYSTem:MARKer {++_markers}";
            _core.Send(new ScpiMessage(marker));
            WaitFor(marker);
            return CommandsSoFar;
        }

        /// <summary>What went out since the connect, without the <c>*IDN?</c> that Core puts around its questions. For a device that is disconnected.</summary>
        public List<string> CommandsSoFar => Board.Transport.Commands.Skip(_seen)
            .Where(command => !command.StartsWith("SYSTem:MARKer", StringComparison.Ordinal) && command != "*IDN?").ToList();

        public void WaitFor(string command) =>
            Assert.True(Eventually(() => Board.Transport.Commands.Skip(_seen).Contains(command)), $"{command} was not sent");

        /// <summary>The other tests need no frame, so the device takes none by itself.</summary>
        public void ListensToFrames() => Device.ListenTo(_core);

        public IReadOnlyList<StartedStream> EachStart(int starts)
        {
            Assert.True(Eventually(() => Board.EachStart.Count >= starts), "the start was not sent");
            return Board.EachStart;
        }

        private static bool Eventually(Func<bool> condition)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                if (clock.Elapsed > HangGuard) { return false; }
                Thread.Sleep(10);
            }

            return true;
        }

        public void Dispose()
        {
            Device.DetachCore();
            _core.Dispose();
            Board.Transport.Dispose();
        }
    }

    /// <summary>What the board streams after a start: the analog mask, the interface, the format and the digital port.</summary>
    private sealed record StartedStream(string Channels, int Interface, string Format, string DigitalPort);

    /// <summary>
    /// The stream state of a board, with the rules that all its connections share. An interface that a
    /// command selected stays until another command changes it. With 0, a start streams to the link that
    /// it came from.
    /// </summary>
    private sealed class SharedBoard
    {
        private readonly Lock _gate = new();
        private readonly int _ownInterface;
        private readonly List<StartedStream> _eachStart = [];
        private bool _streams;
        private int _selected;
        private int _streamsTo;
        private string _channels = "0";
        private string _format = "0";
        private string _digitalPort = "0";
        private bool _isMute;
        private int _standbyAnswers;
        private Action? _onAwake;

        public SharedBoard(ConnectionType connection)
        {
            _ownInterface = connection == ConnectionType.Usb ? 0 : 1;
            Transport = new ScriptedReplyTransport(Reply) { IsUsbConnection = connection == ConnectionType.Usb };
        }

        public ScriptedReplyTransport Transport { get; }

        public bool Streams { get { lock (_gate) { return _streams; } } }

        public string Channels { get { lock (_gate) { return _channels; } } }

        /// <summary>Each start that the board obeyed.</summary>
        public IReadOnlyList<StartedStream> EachStart { get { lock (_gate) { return [.. _eachStart]; } } }

        /// <summary>It gives each start an error and does not stream.</summary>
        public bool RefusesStart { get; set; }

        public bool IsMuteAfterStart { get; set; }

        /// <summary>Two, because Core holds the first one until the second one is there.</summary>
        public void SendsFrames()
        {
            foreach (var counter in new uint[] { 50_000, 100_000 })
            {
                Transport.Answer(Delimited(new DaqifiOutMessage { MsgTimeStamp = counter, AnalogInData = { 100 } }));
            }
        }

        public bool HasError { get; private set; }

        public bool IsMute { set { lock (_gate) { _isMute = value; } } }

        /// <summary>A stream that this app can read: to its own link, in protobuf, with no digital values.</summary>
        public StartedStream OwnStart(string channels) => new(channels, _ownInterface, "0", "0");

        /// <summary>It selected the interface with a command, streams CSV, and has the digital port on.</summary>
        public void AnotherProgramStreams(int streamInterface, string channels)
        {
            lock (_gate)
            {
                (_streams, _selected, _streamsTo) = (true, streamInterface, streamInterface);
                (_channels, _format, _digitalPort) = (channels, "2", "1");
            }
        }

        /// <summary>It answers this many times that it is in standby. Then <paramref name="onAwake"/> runs, before the first answer that it is on.</summary>
        public void IsInStandby(int answers, Action onAwake) { lock (_gate) { (_standbyAnswers, _onAwake) = (answers, onAwake); } }

        public void OtherProgramStops() { lock (_gate) { _streams = false; } }

        private byte[]? Reply(string command)
        {
            var parts = command.Split(' ', 2);
            lock (_gate)
            {
                string? answer = null;
                switch (parts[0])
                {
                    case StreamQuery: answer = _streams ? "1" : "0"; break;
                    case InterfaceQuery: answer = $"{(_streams ? _streamsTo : _selected)}"; break;
                    case "*IDN?": answer = ScriptedReplyTransport.Identification; break;
                    case PowerQuery:
                        answer = _standbyAnswers > 0 ? "0" : "1";
                        if (_standbyAnswers > 0 && --_standbyAnswers == 0) { _onAwake?.Invoke(); }
                        break;
                    case "SYSTem:ERRor?":
                        answer = HasError ? "-200,\"Execution error\"" : "0,\"No error\"";
                        HasError = false;
                        break;
                    case "SYSTem:ERRor:COUNt?" or "SYSTem:STORage:SD:ENAble?": answer = "0"; break;
                    case "SYSTem:SYSInfoPB?": return _isMute ? null : Delimited(Status);
                    case "SYSTem:StopStreamData": _streams = false; break;
                    case "SYSTem:StartStreamData" when RefusesStart: HasError = true; break;
                    case "SYSTem:StartStreamData":
                        _isMute |= IsMuteAfterStart;
                        _streams = true;
                        _streamsTo = _selected == 0 ? _ownInterface : _selected;
                        _eachStart.Add(new StartedStream(_channels, _streamsTo, _format, _digitalPort));
                        break;
                    // The board refuses each of these while it streams.
                    case "SYSTem:STReam:INTerface" when !_streams: _selected = int.Parse(parts[1], CultureInfo.InvariantCulture); break;
                    case "SYSTem:STReam:FORmat" when !_streams: _format = parts[1]; break;
                    case "ENAble:VOLTage:DC" when !_streams: _channels = parts[1]; break;
                    case "DIO:PORt:ENAble" when !_streams: _digitalPort = parts[1]; break;
                }

                return answer is null || _isMute ? null : Encoding.ASCII.GetBytes(answer + "\r\n");
            }
        }

        /// <summary>Below 3.5.0 a board has no capability document, so the start does not wait for one.</summary>
        public static DaqifiOutMessage Status => new()
        {
            DevicePn = "Nq1", DeviceSn = 123, DeviceFwRev = "3.4.0", AnalogInPortNum = 8, AnalogInRes = 4095, DigitalPortNum = 2,
        };

        private static byte[] Delimited(DaqifiOutMessage message)
        {
            using var buffer = new MemoryStream();
            message.WriteDelimitedTo(buffer);
            return buffer.ToArray();
        }
    }
}
