using System.Diagnostics;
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
        Assert.Equal([OnlyAi0], bench.ChannelsAtEachStart(1));
    }

    /// <summary>
    /// The board refused AI0 while the other program streamed, and keeps the channels of that program
    /// when it has ended.
    /// </summary>
    [Fact]
    public void A_start_after_the_other_program_ended_streams_the_channels_of_this_app()
    {
        var bench = NewBench(ConnectionType.Wifi);
        bench.Board.AnotherProgramStreams(0, OnlyAi5);
        bench.Board.OtherProgramStops();

        bench.Device.InitializeStreaming();

        Assert.True(bench.Device.IsStreaming);
        Assert.Equal([OnlyAi0], bench.ChannelsAtEachStart(1));
    }

    /// <summary>
    /// The second start does not ask: the late answer to the first question would be read as its own.
    /// </summary>
    [Fact]
    public void A_board_that_does_not_answer_is_not_started()
    {
        var bench = NewBench(ConnectionType.Wifi);
        bench.Board.AnotherProgramStreams(0, OnlyAi5);
        bench.Board.IsMute = true;

        for (var i = 0; i < 2; i++)
        {
            var refusal = Assert.Throws<CaptureStartBlockedException>(bench.Device.InitializeStreaming);
            Assert.Contains("did not say whether another program uses it", refusal.Message, StringComparison.Ordinal);
            bench.Board.IsMute = false;
        }

        Assert.Equal([StreamQuery], bench.CommandsUntilNow());
        Assert.True(bench.Board.Streams);
    }

    [Fact]
    public async Task A_disconnect_during_the_question_ends_the_start()
    {
        var bench = NewBench(ConnectionType.Wifi);
        bench.Board.IsMute = true;
        var start = Task.Run(() => Record.Exception(bench.Device.InitializeStreaming));
        bench.WaitFor(StreamQuery);

        await Task.Run(bench.Device.Disconnect).WaitAsync(HangGuard);

        Assert.IsType<DeviceNotConnectedException>(await start.WaitAsync(HangGuard));
        Assert.False(bench.Device.IsStreaming);
        Assert.DoesNotContain(bench.Board.Transport.Commands, IsStartOrStop);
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
        Assert.Equal([OnlyAi0], free.ChannelsAtEachStart(1));
        LoggingFleet.Stop([used.Device, free.Device], AppLogger.Instance);
        Assert.DoesNotContain(used.CommandsUntilNow(), IsStartOrStop);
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
            // Below 3.5.0 a board has no capability document, so the start does not wait for one.
            var status = new DaqifiOutMessage { AnalogInPortNum = 8, AnalogInRes = 4095, DigitalPortNum = 2, DeviceFwRev = "3.4.0" };
            _core.UpdateMetadataForTest(metadata => metadata with { FirmwareVersion = "3.4.0" });
            _core.PopulateChannelsFromStatus(status);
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
            return Board.Transport.Commands.Skip(_seen)
                .Where(command => !command.StartsWith("SYSTem:MARKer", StringComparison.Ordinal)).ToList();
        }

        public void WaitFor(string command) =>
            Assert.True(Eventually(() => Board.Transport.Commands.Contains(command)), $"{command} was not sent");

        public IReadOnlyList<string> ChannelsAtEachStart(int starts)
        {
            Assert.True(Eventually(() => Board.ChannelsAtEachStart.Count >= starts), "the start was not sent");
            return Board.ChannelsAtEachStart;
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

    /// <summary>The stream state of a board, with the rules that all its connections share.</summary>
    private sealed class SharedBoard
    {
        private readonly Lock _gate = new();
        private readonly int _ownInterface;
        private readonly List<string> _channelsAtEachStart = [];
        private bool _streams;
        private int _interface;
        private string _channels = "0";
        private bool _isMute;

        public SharedBoard(ConnectionType connection)
        {
            _ownInterface = connection == ConnectionType.Usb ? 0 : 1;
            // Core reads every link of the tests as a network link. Over USB it asks for the SD card in
            // the connect, which these tests do not run, and refuses a start until that is known.
            Transport = new ScriptedReplyTransport(Reply);
        }

        public ScriptedReplyTransport Transport { get; }

        public bool Streams { get { lock (_gate) { return _streams; } } }

        public string Channels { get { lock (_gate) { return _channels; } } }

        /// <summary>The analog mask that the board had at each start that it obeyed.</summary>
        public IReadOnlyList<string> ChannelsAtEachStart { get { lock (_gate) { return [.. _channelsAtEachStart]; } } }

        public bool IsMute { set { lock (_gate) { _isMute = value; } } }

        public void AnotherProgramStreams(int streamInterface, string channels)
        {
            lock (_gate) { (_streams, _interface, _channels) = (true, streamInterface, channels); }
        }

        public void OtherProgramStops() { lock (_gate) { _streams = false; } }

        private byte[]? Reply(string command)
        {
            lock (_gate)
            {
                string? answer = null;
                if (command == StreamQuery) { answer = _streams ? "1" : "0"; }
                else if (command == InterfaceQuery) { answer = $"{_interface}"; }
                else if (command == "SYSTem:ERRor?") { answer = "0,\"No error\""; }
                else if (command.StartsWith("SYSTem:StopStreamData", StringComparison.Ordinal)) { _streams = false; }
                else if (command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal))
                {
                    (_streams, _interface) = (true, _ownInterface);
                    _channelsAtEachStart.Add(_channels);
                }
                else if (command.StartsWith("ENAble:VOLTage:DC ", StringComparison.Ordinal) && !_streams)
                {
                    _channels = command["ENAble:VOLTage:DC ".Length..];
                }

                return answer is null || _isMute ? null : Encoding.ASCII.GetBytes(answer + "\r\n");
            }
        }
    }
}
