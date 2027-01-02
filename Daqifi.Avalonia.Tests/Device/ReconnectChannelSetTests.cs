using System.Collections.Concurrent;
using Daqifi.Core.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Issue #878: a board that disconnected and connected again in the same session came back with
/// no active channel, so the user had to select every channel again before START. The connect
/// still clears the set the board reports (#165); the app now turns on again the set that was
/// active when the same board (same serial number) last left this run.
/// </summary>
/// <remarks>
/// A reconnect makes a new device object for the same board, so each test connects a second
/// <see cref="ReconnectingBenchDevice"/> with the same serial number. Most tests use their own
/// <see cref="ConnectionManager"/>, which is one run of the app. The profile test needs the
/// production singletons, because the #829 reapply listens to <c>ConnectionManager.Instance</c>.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ReconnectChannelSetTests : IDisposable
{
    private readonly List<IChannel> _subscribed = [];
    private readonly List<ReconnectingBenchDevice> _created = [];

    public void Dispose()
    {
        foreach (var device in _created)
        {
            device.Dispose();
        }
    }

    /// <summary>A bench device whose connect and disconnect touch no transport.</summary>
    /// <remarks>
    /// <c>Disconnect</c> clears the channels, as the production one does, so a set read after it
    /// would be empty. The Core device stays alive for <see cref="CoreBackedBenchDevice.Dispose"/>.
    /// </remarks>
    private sealed class ReconnectingBenchDevice(int analogInputs) : CoreBackedBenchDevice(analogInputs)
    {
        public override bool Connect() => true;

        public override bool Disconnect()
        {
            DataChannels.Clear();
            return true;
        }

        /// <summary>What Core reports when the cable is pulled.</summary>
        public void Drop() =>
            OnCoreStatusChanged(this, new DeviceStateChangedEventArgs(DeviceState.Ready, DeviceState.Lost));
    }

    private ConnectionManager NewRun(DaqifiSettings? settings = null) =>
        new(() => _subscribed.ToList(), c => _subscribed.Remove(c),
            settings, subscribeChannel: c => _subscribed.Add(c));

    private ReconnectingBenchDevice Board(string serial, int inputs = 8)
    {
        var device = new ReconnectingBenchDevice(inputs) { Name = serial, DeviceSerialNo = serial, MacAddress = "" };
        _created.Add(device);
        device.Metadata = device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        for (var i = 0; i < inputs; i++)
        {
            device.AddAnalogInput(i, $"AI{i}");
        }
        return device;
    }

    private static async Task Connect(ConnectionManager manager, IStreamingDevice device)
    {
        var result = await manager.Connect(device);
        Assert.True(result.IsConnected);
    }

    /// <summary>What a click on a tile does: on the device, then in the logger.</summary>
    private static void Select(IStreamingDevice device, Action<IChannel> subscribe, params string[] names)
    {
        foreach (var name in names)
        {
            var channel = device.DataChannels.Single(c => c.Name == name);
            device.AddChannel(channel);
            subscribe(channel);
        }
    }

    /// <summary>
    /// What the drawer's DISCONNECT does (<c>DaqifiViewModel.DisconnectDevice</c>): the set is
    /// recorded, the device's channels leave the logger (#899), then the manager disconnects.
    /// </summary>
    private static void UserDisconnect(ConnectionManager manager, IStreamingDevice device)
    {
        manager.RememberChannelSet(device);
        manager.ReleaseChannels(device);
        manager.Disconnect(device);
    }

    private static string[] ActiveNames(IStreamingDevice device) =>
        device.DataChannels.Where(c => c.IsActive).Select(c => c.Name).Order().ToArray();

    private string[] SubscribedNames(IStreamingDevice device) =>
        _subscribed.Where(c => device.DataChannels.Any(d => ReferenceEquals(d, c)))
            .Select(c => c.Name).Order().ToArray();

    [Fact]
    public async Task The_same_board_connected_again_gets_its_active_channels_back()
    {
        var manager = NewRun();
        var first = Board("SN-878-SAME");
        await Connect(manager, first);
        Assert.Empty(ActiveNames(first)); // a board this run has not seen starts empty (#165)
        Select(first, _subscribed.Add, "AI0", "AI1", "AI2", "AI3");

        UserDisconnect(manager, first);
        var again = Board("SN-878-SAME");
        await Connect(manager, again);

        Assert.Equal(["AI0", "AI1", "AI2", "AI3"], ActiveNames(again));
        Assert.Equal(["AI0", "AI1", "AI2", "AI3"], SubscribedNames(again));
        Assert.Equal("15", again.LastAdcMask()); // AI0..AI3 reached the board
    }

    [Fact]
    public async Task A_board_that_dropped_gets_its_active_channels_back()
    {
        var manager = NewRun();
        var first = Board("SN-878-DROP");
        await Connect(manager, first);
        Select(first, _subscribed.Add, "AI1", "AI3");

        first.Drop();
        Assert.DoesNotContain(first, manager.ConnectedDevices);
        var again = Board("SN-878-DROP");
        await Connect(manager, again);

        Assert.Equal(["AI1", "AI3"], ActiveNames(again));
        Assert.Equal(["AI1", "AI3"], SubscribedNames(again));
    }

    /// <summary>
    /// Issue #888 with #878: the USB auto-reconnect connects through <see cref="ConnectionManager.Connect"/>,
    /// so a board that comes back on its cable gets its active channels back too. The reconnector
    /// reads only the serial number and the port of the dropped device, so a serial device stands in
    /// for it; discovery finds the bench device that the connect then connects.
    /// </summary>
    [Fact]
    public async Task A_board_that_the_USB_reconnect_connects_again_gets_its_active_channels_back()
    {
        const string serial = "SN-888-AUTO";
        const string port = "/dev/cu.usbmodem-test-888-878";
        var manager = NewRun();
        var first = Board(serial);
        await Connect(manager, first);
        Select(first, _subscribed.Add, "AI0", "AI2", "AI5");

        first.Drop();
        Assert.DoesNotContain(first, manager.ConnectedDevices);

        var again = Board(serial);
        var ports = new List<string>();
        var reconnected = new List<IStreamingDevice>();
        var reconnector = new Daqifi.Desktop.Device.SerialDevice.UsbReplugReconnector(
            () => ports.ToList(),
            _ => Task.FromResult<IStreamingDevice?>(again),
            d => manager.Connect(d),
            d => manager.Disconnect(d),
            () => manager.ConnectedDevices,
            () => DateTime.UtcNow,
            _ => new TaskCompletionSource().Task);
        Assert.True(reconnector.Watch(
            new Daqifi.Desktop.Device.SerialDevice.SerialStreamingDevice(port) { DeviceSerialNo = serial },
            reconnected.Add));

        ports.Add(port); // the cable is back
        await reconnector.PollOnceAsync();

        Assert.Same(again, Assert.Single(reconnected));
        Assert.Contains(again, manager.ConnectedDevices);
        Assert.Equal(["AI0", "AI2", "AI5"], ActiveNames(again));
        Assert.Equal(["AI0", "AI2", "AI5"], SubscribedNames(again));
    }

    /// <summary>
    /// Review of PR #884: Core rebuilds the device's channel list (clear, then add) on a background
    /// thread, so a drop can find it empty. The logger still holds the selection, by serial number.
    /// </summary>
    [Fact]
    public async Task A_drop_while_the_channel_list_is_empty_keeps_the_selection()
    {
        var manager = NewRun();
        var first = Board("SN-878-EMPTY-LIST");
        await Connect(manager, first);
        Select(first, _subscribed.Add, "AI1");
        Assert.Equal(first.DeviceSerialNo, _subscribed.Single().DeviceSerialNo);

        first.DataChannels.Clear(); // the moment between Core's clear and its add
        first.Drop();
        var again = Board("SN-878-EMPTY-LIST");
        await Connect(manager, again);

        Assert.Equal(["AI1"], ActiveNames(again));
        Assert.Equal(["AI1"], SubscribedNames(again));
    }

    [Fact]
    public async Task A_different_board_starts_with_no_active_channel()
    {
        var manager = NewRun();
        var first = Board("SN-878-FIRST");
        await Connect(manager, first);
        Select(first, _subscribed.Add, "AI0", "AI1");
        UserDisconnect(manager, first);

        var other = Board("SN-878-OTHER");
        await Connect(manager, other);

        Assert.Empty(ActiveNames(other));
        Assert.Empty(SubscribedNames(other));
    }

    [Fact]
    public async Task A_board_cleared_before_it_left_comes_back_cleared()
    {
        var manager = NewRun();
        var first = Board("SN-878-CLEAR");
        await Connect(manager, first);
        Select(first, _subscribed.Add, "AI0", "AI1");
        UserDisconnect(manager, first);
        var second = Board("SN-878-CLEAR");
        await Connect(manager, second);
        Assert.Equal(["AI0", "AI1"], ActiveNames(second));

        foreach (var channel in second.DataChannels) { _subscribed.Remove(channel); }
        second.RemoveAllChannels();
        UserDisconnect(manager, second);
        var third = Board("SN-878-CLEAR");
        await Connect(manager, third);

        Assert.Empty(ActiveNames(third));
        Assert.Empty(SubscribedNames(third));
    }

    /// <summary>A new run of the app, with the same settings file, gives the board its inputs back.</summary>
    [Fact]
    public async Task A_new_run_of_the_app_gives_the_same_board_its_active_channels_back()
    {
        var file = SettingsFile();
        var firstRun = NewRun(new DaqifiSettings(file));
        var first = Board("SN-878-RUN");
        await Connect(firstRun, first);
        Assert.Empty(ActiveNames(first));
        Select(first, _subscribed.Add, "AI0", "AI3");
        UserDisconnect(firstRun, first);

        var nextRun = NewRun(new DaqifiSettings(file));
        var again = Board("SN-878-RUN");
        await Connect(nextRun, again);
        var other = Board("SN-878-RUN-OTHER");
        await Connect(nextRun, other);

        Assert.Equal(["AI0", "AI3"], ActiveNames(again));
        Assert.Equal(["AI0", "AI3"], SubscribedNames(again));
        Assert.Equal("9", again.LastAdcMask());
        Assert.Empty(ActiveNames(other));
        Assert.Equal("2 inputs from last time are on again.", nextRun.ChannelSets.Restored.Text);
        Assert.False(firstRun.ChannelSets.Restored.IsShown);
    }

    /// <summary>
    /// The profile of a setup is not active after a restart, but its inputs are on again. They come back at its rate,
    /// not at the rate the user chose for other work, until the user chooses a rate.
    /// </summary>
    [Theory]
    [InlineData(1000, null, 1000)]
    [InlineData(1, null, 1)]
    [InlineData(1000, 250, 250)]
    [InlineData(null, null, 50)]
    public async Task The_inputs_of_an_earlier_run_come_back_at_the_rate_they_ran_at(int? profile, int? chosenLater, int expected)
    {
        var file = SettingsFile();
        var settings = new DaqifiSettings(file);
        settings.RememberStreamingFrequency("SN-RATE", 50);
        var firstRun = NewRun(settings);
        var first = Board("SN-RATE");
        await Connect(firstRun, first);
        if (profile is { } rate) { firstRun.NoteProfileRate(first, rate); }
        Select(first, _subscribed.Add, "AI0");
        firstRun.RememberRunningChannelSet(first); // START. The app then ends, and no board leaves.
        if (chosenLater is { } chosen) { settings.RememberStreamingFrequency("SN-RATE", chosen); }

        // A third run too: the second one starts the restored inputs as they are.
        for (var run = 2; run <= 3; run++)
        {
            var again = Board("SN-RATE");
            var manager = NewRun(new DaqifiSettings(file));
            await Connect(manager, again);

            Assert.Equal(["AI0"], ActiveNames(again));
            Assert.Equal(expected, again.StreamingFrequency);
            manager.RememberRunningChannelSet(again);

            // The cable is pulled and put back.
            UserDisconnect(manager, again);
            var back = Board("SN-RATE");
            await Connect(manager, back);
            Assert.Equal(expected, back.StreamingFrequency);
        }
    }

    /// <summary>
    /// The notice about the inputs of an earlier run goes away when the user changes an input, when the
    /// board starts a run and when it leaves. A connect in the same run shows none.
    /// </summary>
    [Theory]
    [InlineData("other input on")]
    [InlineData("input off")]
    [InlineData("run starts")]
    [InlineData("closed")]
    [InlineData("leaves")]
    public async Task The_notice_about_restored_inputs_goes_away(string how)
    {
        var settings = new DaqifiSettings(SettingsFile());
        settings.RememberChannelSet("SN-NOTICE", [(ChannelType.Analog, 0), (ChannelType.Analog, 3)]);
        var manager = NewRun(settings);
        var board = Board("SN-NOTICE");
        await Connect(manager, board);
        var notice = manager.ChannelSets.Restored;
        Assert.True(notice.IsShown);

        switch (how)
        {
            case "other input on": board.AddChannel(board.DataChannels[1]); break;
            case "input off": board.RemoveChannel(board.DataChannels[0]); break;
            case "run starts": manager.RememberRunningChannelSet(board); break;
            case "closed": notice.Dismiss(); break;
            default: UserDisconnect(manager, board); break;
        }

        Assert.False(notice.IsShown, how);
        Assert.Empty(notice.Text);
        if (how == "leaves")
        {
            var again = Board("SN-NOTICE");
            await Connect(manager, again);
            Assert.Equal(["AI0", "AI3"], ActiveNames(again));
            Assert.False(notice.IsShown, "a connect in the same run");
        }
    }

    [Fact]
    public async Task Start_clean_turns_off_the_restored_inputs_of_every_board()
    {
        Daqifi.Desktop.App.InitializeMobile(); // the logger that the inputs leave
        var settings = new DaqifiSettings(SettingsFile());
        settings.RememberStreamingFrequency("SN-CLEAN-1", 50);
        settings.RememberStreamingFrequency("SN-CLEAN-2", 50);
        settings.NoteProfileRate("SN-CLEAN-1", 1000);
        settings.NoteProfileRate("SN-CLEAN-2", 1000);
        settings.RememberChannelSet("SN-CLEAN-1", [(ChannelType.Analog, 0), (ChannelType.Analog, 3)]);
        settings.RememberChannelSet("SN-CLEAN-2", [(ChannelType.Analog, 5)]);
        var manager = NewRun(settings);
        var (first, second) = (Board("SN-CLEAN-1"), Board("SN-CLEAN-2"));
        await Connect(manager, first);
        await Connect(manager, second);
        Assert.Equal("3 inputs from last time are on again, on 2 devices.", manager.ChannelSets.Restored.Text);

        Assert.Equal((1000, 1000), (first.StreamingFrequency, second.StreamingFrequency));
        // What the rate control does for a pick, here of the rate that came back.
        settings.RememberStreamingFrequency("SN-CLEAN-2", 1000);

        manager.ChannelSets.Restored.StartClean();

        Assert.Empty(ActiveNames(first));
        Assert.Empty(ActiveNames(second));
        Assert.Equal((50, 1000), (first.StreamingFrequency, second.StreamingFrequency));
        Assert.False(manager.ChannelSets.Restored.IsShown);
    }

    /// <summary>The app was ended while a recording ran, so the board never left the run.</summary>
    [Fact]
    public async Task An_app_that_ended_during_a_recording_gives_the_channels_back()
    {
        var file = SettingsFile();
        var firstRun = NewRun(new DaqifiSettings(file));
        var first = Board("SN-878-KILLED");
        await Connect(firstRun, first);
        Select(first, _subscribed.Add, "AI2");
        firstRun.RememberRunningChannelSet(first);
        _subscribed.Clear(); // the process is gone, and the logger with it

        var again = Board("SN-878-KILLED");
        await Connect(NewRun(new DaqifiSettings(file)), again);

        Assert.Equal(["AI2"], ActiveNames(again));
    }

    /// <summary>A run with outputs only says nothing about the inputs, so the ones of last time stay.</summary>
    [Fact]
    public void A_run_with_no_input_keeps_the_inputs_of_last_time()
    {
        var settings = new DaqifiSettings(SettingsFile());
        settings.RememberChannelSet("SN-878-OUTPUTS", [(ChannelType.Analog, 2)]);
        var manager = NewRun(settings);

        manager.RememberRunningChannelSet(Board("SN-878-OUTPUTS"));

        Assert.Equal([(ChannelType.Analog, 2)], manager.ChannelSets.Recall("SN-878-OUTPUTS"));
    }

    /// <summary>A start records the set of that moment; the departure still records the last one.</summary>
    [Fact]
    public async Task A_change_after_a_recording_is_kept_when_the_board_leaves()
    {
        var manager = NewRun();
        var first = Board("SN-878-AFTER-RUN");
        await Connect(manager, first);
        Select(first, _subscribed.Add, "AI0");
        manager.RememberRunningChannelSet(first);
        Select(first, _subscribed.Add, "AI4");
        UserDisconnect(manager, first);

        var again = Board("SN-878-AFTER-RUN");
        await Connect(manager, again);

        Assert.Equal(["AI0", "AI4"], ActiveNames(again));
    }

    private static string SettingsFile() =>
        Path.Combine(TestDataDirectory.ProcessDirectory, "settings", $"DAQifiConfiguration-{Guid.NewGuid():N}.xml");

    /// <summary>
    /// Review of PR #884: Core records a channel as active only when its command goes out, and
    /// right after a connect it can park the restore behind another operation. A board that leaves
    /// again while the restore is parked (a bouncing USB link) must keep the selection, for a drop
    /// and for the drawer's DISCONNECT alike.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_board_that_leaves_again_while_its_restore_is_parked_keeps_the_selection(bool drop)
    {
        var manager = NewRun();
        var first = Board("SN-878-PARKED-" + drop);
        await Connect(manager, first);
        Select(first, _subscribed.Add, "AI1");
        UserDisconnect(manager, first);

        var second = Board("SN-878-PARKED-" + drop);
        var (holding, release) = Hold(second);
        await holding.WaitAsync(Patience);
        await Connect(manager, second);
        Assert.Empty(ActiveNames(second)); // the restore is parked
        Assert.Equal(["AI1"], SubscribedNames(second));
        if (drop) { second.Drop(); } else { UserDisconnect(manager, second); }
        await release();

        var third = Board("SN-878-PARKED-" + drop);
        await Connect(manager, third);

        Assert.Equal(["AI1"], ActiveNames(third));
        Assert.Equal(["AI1"], SubscribedNames(third));
    }

    /// <summary>Review of PR #884: a clear by the user while the restore is parked is still a clear.</summary>
    [Fact]
    public async Task A_clear_while_the_restore_is_parked_comes_back_cleared()
    {
        var manager = NewRun();
        var first = Board("SN-878-PARKED-CLEAR");
        await Connect(manager, first);
        Select(first, _subscribed.Add, "AI1");
        UserDisconnect(manager, first);

        var second = Board("SN-878-PARKED-CLEAR");
        var (holding, release) = Hold(second);
        await holding.WaitAsync(Patience);
        await Connect(manager, second);
        foreach (var channel in second.DataChannels) { _subscribed.Remove(channel); }
        second.RemoveAllChannels();
        UserDisconnect(manager, second);
        await release();

        var third = Board("SN-878-PARKED-CLEAR");
        await Connect(manager, third);

        Assert.Empty(ActiveNames(third));
        Assert.Empty(SubscribedNames(third));
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Holds the device with a Core exclusive operation, as an SD listing or a status read does
    /// right after a connect, so Core parks a channel command until <c>Release</c>.
    /// </summary>
    private static (Task Holding, Func<Task> Release) Hold(CoreBackedBenchDevice device)
    {
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = device.Core.RunExclusiveAsync(async _ =>
        {
            holding.TrySetResult();
            await release.Task.ConfigureAwait(false);
        });

        return (holding.Task, async () =>
        {
            release.TrySetResult();
            await operation.WaitAsync(Patience);
        });
    }

    /// <summary>A board with no serial number cannot be told from another one, so nothing is kept for it.</summary>
    [Fact]
    public async Task A_board_with_no_serial_number_starts_with_no_active_channel()
    {
        var manager = NewRun();
        var first = Board("");
        await Connect(manager, first);
        Select(first, _subscribed.Add, "AI0", "AI1");
        UserDisconnect(manager, first);

        var next = Board("");
        await Connect(manager, next);

        Assert.Empty(ActiveNames(next));
    }

    [Fact]
    public async Task An_input_the_board_no_longer_has_is_skipped()
    {
        var manager = NewRun();
        var first = Board("SN-878-FEWER", inputs: 8);
        await Connect(manager, first);
        Select(first, _subscribed.Add, "AI1", "AI6");
        UserDisconnect(manager, first);

        var again = Board("SN-878-FEWER", inputs: 4);
        await Connect(manager, again);

        Assert.Equal(["AI1"], ActiveNames(again));
        Assert.Equal(["AI1"], SubscribedNames(again));
    }

    /// <summary>
    /// Several boards can leave at the same time, each on its own thread. Each release must find all
    /// the channels of its own board in the logger and none of another board, also while the other
    /// releases change the list. The boards have the same channel names.
    /// </summary>
    [Fact]
    public void Boards_that_leave_at_the_same_time_each_release_their_own_channels()
    {
        Daqifi.Desktop.App.InitializeMobile();
        var logger = LoggingManager.Instance;
        var released = new ConcurrentBag<(int Thread, IChannel Channel)>();
        var manager = new ConnectionManager(
            () => logger.SubscribedChannels,
            channel => { released.Add((Environment.CurrentManagedThreadId, channel)); logger.Unsubscribe(channel); });
        var stays = Board("SN-STAYS");
        var leaving = Enumerable.Range(0, 4).Select(i => Board($"SN-LEAVES-{i}")).ToList();
        try
        {
            foreach (var channel in stays.DataChannels) { logger.Subscribe(channel); }
            for (var round = 0; round < 25; round++)
            {
                foreach (var channel in leaving.SelectMany(b => b.DataChannels)) { logger.Subscribe(channel); }
                released.Clear();
                using var together = new Barrier(leaving.Count);
                var threads = leaving.Select(board => new Thread(() =>
                {
                    together.SignalAndWait();
                    manager.ReleaseChannels(board);
                })).ToList();
                threads.ForEach(t => t.Start());
                threads.ForEach(t => t.Join());

                Assert.Equal(
                    leaving.Select(b => $"{b.DeviceSerialNo}: {b.DataChannels.Count}").Order(),
                    released.GroupBy(r => r.Thread)
                        .Select(g => $"{Assert.Single(g.Select(r => r.Channel.DeviceSerialNo).Distinct())}: {g.Count()}").Order());
                Assert.Equal(stays.DataChannels, logger.SubscribedChannels.Where(c => c.DeviceSerialNo!.StartsWith("SN-", StringComparison.Ordinal)));
            }
        }
        finally
        {
            foreach (var channel in leaving.Append(stays).SelectMany(b => b.DataChannels)) { logger.Unsubscribe(channel); }
        }
    }

    /// <summary>
    /// #829: an active profile is applied again when its board connects again. The remembered set
    /// goes on before the device is listed and the profile after it, so the profile wins.
    /// </summary>
    [Fact]
    public async Task An_active_profile_wins_over_the_remembered_set()
    {
        Daqifi.Desktop.App.InitializeMobile();
        var pane = new ProfilesPaneViewModel();
        var manager = ConnectionManager.Instance;
        Action<IChannel> subscribe = LoggingManager.Instance.Subscribe;
        Profile? profile = null;
        IStreamingDevice? connected = null;
        try
        {
            var first = Board("SN-878-PROFILE");
            await Connect(manager, first);
            connected = first;
            Select(first, subscribe, "AI1", "AI3");
            var before = LoggingManager.Instance.SubscribedProfiles.ToList();
            pane.NewProfileName = "Reconnect profile 878";
            pane.SaveCurrentSettingsCommand.Execute(null);
            profile = LoggingManager.Instance.SubscribedProfiles.Except(before).Single();
            await pane.ActivateProfileCommand.ExecuteAsync(profile);
            Assert.True(profile.IsProfileActive);

            // The user changes the set while the profile is active, then the board leaves.
            foreach (var channel in first.DataChannels) { LoggingManager.Instance.Unsubscribe(channel); }
            first.RemoveAllChannels();
            Select(first, subscribe, "AI0", "AI2");
            manager.RememberChannelSet(first);
            Assert.Equal(first.StreamingFrequency, DaqifiSettings.Instance.RememberedProfileRate("SN-878-PROFILE"));
            manager.ReleaseChannels(first);
            manager.Disconnect(first);
            connected = null;

            var again = Board("SN-878-PROFILE");
            await Connect(manager, again);
            connected = again;

            Assert.Equal(["AI1", "AI3"], ActiveNames(again));
            Assert.Equal(["AI1", "AI3"],
                LoggingManager.Instance.SubscribedChannels
                    .Where(c => again.DataChannels.Any(d => ReferenceEquals(d, c)))
                    .Select(c => c.Name).Order().ToArray());
        }
        finally
        {
            if (profile != null)
            {
                profile.IsProfileActive = false;
                profile.ActivatedDevices.Clear();
                try { LoggingManager.Instance.UnsubscribeProfile(profile); } catch { /* best-effort cleanup */ }
            }
            if (connected != null)
            {
                foreach (var channel in connected.DataChannels.ToList())
                {
                    try { LoggingManager.Instance.Unsubscribe(channel); } catch { /* best-effort cleanup */ }
                }
                try { manager.Disconnect(connected); } catch { /* best-effort cleanup */ }
            }
            pane.Cleanup();
        }
    }
}
