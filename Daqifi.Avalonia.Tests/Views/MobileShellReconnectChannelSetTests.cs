using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// #1200: on the phone, a connect of the same board again in the same run turned every analog
/// input on again (the #838 default), so the set the user chose was lost after a WiFi drop or a
/// Disconnect. The phone now keeps the set in the desktop's per-serial memory (#878) and gives it
/// back at the next connect of that board.
/// </summary>
/// <remarks>
/// Built as <c>MobileShellOneChannelSelectionTests</c>: the app's device wrapper over a real Core
/// device on a capturing transport, so the active state and the enable mask on the wire are Core's
/// own. Each connect is a new device object with the same serial number, as a reconnect on the
/// phone is. Each test has its own <see cref="ChannelSetMemory"/>, so no other test sees its sets.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileShellReconnectChannelSetTests : IDisposable
{
    private const int AnalogPorts = 4;
    private const int DigitalPorts = 2;
    private const string Serial = "SHELL-1200";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly List<(CapturingTransport Transport, CoreStreamingDevice Core)> _cores = [];
    private readonly List<MobileShellViewModel> _shells = [];
    private readonly ChannelSetMemory _memory = new();
    private readonly MobileShellViewModel _shell;
    private ProfilesPaneViewModel? _profilesTab;
    private ShellTestDevice? _connected;
    private DatabaseLogger? _writer;

    public MobileShellReconnectChannelSetTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _shell = NewShell();
    }

    public void Dispose()
    {
        // The profiles live in the process-wide LoggingManager; leave none for the next test.
        foreach (var profile in LoggingManager.Instance.SubscribedProfiles.ToList())
        {
            profile.IsProfileActive = false;
            try { LoggingManager.Instance.UnsubscribeProfile(profile); } catch { /* best-effort cleanup */ }
        }
        _profilesTab?.Cleanup();
        foreach (var shell in _shells) { shell.Dispose(); }
        if (_writer is not null)
        {
            LoggingManager.Instance.Loggers.Remove(_writer);
            _writer.Dispose();
        }

        foreach (var channel in LoggingManager.Instance.SubscribedChannels.Where(c => c.DeviceSerialNo == Serial).ToList())
        {
            LoggingManager.Instance.Unsubscribe(channel);
        }

        foreach (var (transport, core) in _cores)
        {
            transport.CloseStream();
            core.Dispose();
            transport.Dispose();
        }
        // A log to the device puts the shared manager in the SD card mode, and its end does not change that.
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
    }

    /// <summary>The issue's steps: AI0 and AI3, Disconnect, Connect. The same two come back, and only they go to the board.</summary>
    [Fact]
    public void After_Disconnect_the_same_board_gets_its_inputs_back()
    {
        Connect(NewDevice(out _));
        Select(0, 3);

        _shell.DisconnectCommand.Execute(null);
        var transport = Connect(NewDevice(out _));

        Assert.Equal([0, 3], SelectedInPicker());
        Assert.True(transport.WaitForSentText("ENAble:VOLTage:DC 9", Patience), transport.SentText);
        Assert.DoesNotContain("ENAble:VOLTage:DC 15", transport.SentText, StringComparison.Ordinal);
    }

    /// <summary>
    /// The system can end the app on a phone at any time, and then no board leaves. The start of a
    /// run has written the set, and a new process with the same settings file gives it back.
    /// </summary>
    [Fact]
    public async Task After_a_restart_of_the_app_the_same_board_gets_its_inputs_back()
    {
        var settings = TestSettings.Private();
        _shell.ChannelSets = new ChannelSetMemory(() => settings);
        Connect(NewDevice(out _));
        Select(0, 3);
        _shell.StreamToggleCommand.Execute(null);
        await Eventually.True(() => _shell.IsStreaming && !_shell.IsStartingStream);

        var restarted = NewShell();
        restarted.ChannelSets = new ChannelSetMemory(() => settings);
        var again = NewDevice(out _);
        again.AdoptInto(restarted);

        Assert.Equal([(ChannelType.Analog, 0), (ChannelType.Analog, 3)], ActiveChannels(again));
        Assert.Equal("2 inputs from last time are on again.", restarted.RestoredInputs.Text);
        Assert.False(_shell.RestoredInputs.IsShown);

        restarted.StreamToggleCommand.Execute(null);
        Assert.False(restarted.RestoredInputs.IsShown);
    }

    /// <summary>The picker, and so the next start, has the rate of the profile that the inputs ran at.</summary>
    [Fact]
    public void After_a_restart_the_inputs_of_a_profile_come_back_at_its_rate()
    {
        var settings = TestSettings.Private();
        var serial = NewDevice(out _).DeviceSerialNo;
        settings.RememberStreamingFrequency(serial, 50);
        settings.NoteProfileRate(serial, 1000);
        settings.RememberChannelSet(serial, [(ChannelType.Analog, 0)]);

        var restarted = NewShell();
        restarted.ChannelSets = new ChannelSetMemory(() => settings);
        restarted.StreamingFrequencyMemory = settings;
        var again = NewDevice(out _);
        again.AdoptInto(restarted);

        Assert.Equal([(ChannelType.Analog, 0)], ActiveChannels(again));
        Assert.Equal(1000, again.StreamingFrequency);
        Assert.Equal(1000, restarted.SampleRate);
        Assert.Equal(50, settings.RememberedStreamingFrequency(serial));
    }

    /// <summary>A pick counts as the user's, also when it ends at the rate that came back with the inputs.</summary>
    [Theory]
    [InlineData(new int[0], 50)]
    [InlineData(new[] { 250 }, 250)]
    [InlineData(new[] { 250, 1000 }, 1000)]
    public void Start_clean_gives_back_the_users_rate_unless_the_user_picked_one_since(int[] picks, int expected)
    {
        var settings = TestSettings.Private();
        var serial = NewDevice(out _).DeviceSerialNo;
        settings.RememberStreamingFrequency(serial, 50);
        settings.NoteProfileRate(serial, 1000);
        settings.RememberChannelSet(serial, [(ChannelType.Analog, 0)]);
        var restarted = NewShell();
        restarted.ChannelSets = new ChannelSetMemory(() => settings);
        restarted.StreamingFrequencyMemory = settings;
        var again = NewDevice(out _);
        again.AdoptInto(restarted);
        Assert.Equal(1000, restarted.SampleRate);
        foreach (var pick in picks) { restarted.SampleRate = pick; }

        restarted.StartCleanCommand.Execute(null);

        Assert.Equal((expected, expected), (again.StreamingFrequency, restarted.SampleRate));
    }

    /// <summary>START CLEAN also turns off an input that Core has not turned on yet, and a board that leaves then keeps none.</summary>
    [Fact]
    public async Task Start_clean_turns_every_input_off_also_while_they_are_on_their_way()
    {
        var settings = TestSettings.Private();
        settings.RememberChannelSet(Serial, [(ChannelType.Analog, 0), (ChannelType.Digital, 1)]);
        _shell.ChannelSets = new ChannelSetMemory(() => settings);
        var held = NewDevice(out var core);
        var release = await HoldTheDeviceAsync(core);
        try
        {
            Connect(held);
            Assert.Empty(ActiveChannels(held));
            Assert.Equal("Asked for 2 inputs from last time. 0 are on.", _shell.RestoredInputs.Text);

            _shell.StartCleanCommand.Execute(null);
        }
        finally
        {
            await release();
        }

        Assert.False(_shell.RestoredInputs.IsShown);
        await Eventually.True(() => ActiveChannels(held).Length == 0);
        _shell.DisconnectCommand.Execute(null);
        Assert.Null(settings.RememberedChannelSet(Serial));
    }

    /// <summary>The notice says that the inputs are on when they are, and not when the app asks for them.</summary>
    [Fact]
    public async Task The_notice_says_on_again_when_the_held_inputs_are_on()
    {
        RememberTwoInputsOfAnEarlierRun();
        var held = NewDevice(out var core);
        var release = await HoldTheDeviceAsync(core);
        var notice = _shell.RestoredInputs;
        var texts = new List<string>();
        notice.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(notice.Text)) { lock (texts) { texts.Add(notice.Text); } } };
        try
        {
            Connect(held);
            Assert.Equal("Asked for 2 inputs from last time. 0 are on.", notice.Text);
        }
        finally
        {
            await release();
        }

        // The view reads the text when it is announced, so the last announcement must have the right one.
        await Eventually.True(() => { lock (texts) { return texts[^1] == "2 inputs from last time are on again."; } });
        Assert.Equal(2, ActiveChannels(held).Length);
    }

    /// <summary>A command that is refused turns nothing on. The notice must not say that it did, and START CLEAN still closes it.</summary>
    [Fact]
    public void The_notice_does_not_say_on_again_after_a_command_that_was_refused()
    {
        RememberTwoInputsOfAnEarlierRun();
        var device = NewDevice(out var core);
        core.StartStreaming(); // a board that streams refuses a change of its inputs

        Connect(device);

        Assert.Empty(ActiveChannels(device));
        Assert.Equal("Asked for 2 inputs from last time. 0 are on.", _shell.RestoredInputs.Text);
        _shell.StartCleanCommand.Execute(null);
        Assert.False(_shell.RestoredInputs.IsShown);
    }

    private void RememberTwoInputsOfAnEarlierRun()
    {
        var settings = TestSettings.Private();
        settings.RememberChannelSet(Serial, [(ChannelType.Analog, 0), (ChannelType.Digital, 1)]);
        _shell.ChannelSets = new ChannelSetMemory(() => settings);
    }

    /// <summary>A board with no input on starts after a restart as a new one does: every analog input (#838).</summary>
    [Fact]
    public void After_a_restart_a_board_that_was_cleared_starts_with_every_analog_input()
    {
        var settings = TestSettings.Private();
        _shell.ChannelSets = new ChannelSetMemory(() => settings);
        Connect(NewDevice(out _));
        Select(1);
        _shell.DisconnectCommand.Execute(null);
        Assert.NotNull(settings.RememberedChannelSet(Serial));
        Connect(NewDevice(out _));
        Select();
        _shell.DisconnectCommand.Execute(null);

        _shell.ChannelSets = new ChannelSetMemory(() => settings);
        Connect(NewDevice(out _));

        Assert.Equal([0, 1, 2, 3], SelectedInPicker());
    }

    /// <summary>The WiFi drop: the device reports the connection gone, and the next connect gets the set back.</summary>
    [Fact]
    public void After_a_drop_the_same_board_gets_its_inputs_back()
    {
        var first = NewDevice(out _);
        Connect(first);
        Select(0);

        first.DetachCore();
        first.RaisePropertyChanged(nameof(AbstractStreamingDevice.IsConnected));
        Assert.StartsWith("Lost connection to", _shell.Status, StringComparison.Ordinal);

        Connect(NewDevice(out _));

        Assert.Equal([0], SelectedInPicker());
    }

    /// <summary>The hidden reconnect left the board alone, so the phone says why and when to connect.</summary>
    [Theory]
    [InlineData(OtherProgramUse.Known, "is in use by another program", "Wait until it has finished, then connect again.")]
    [InlineData(OtherProgramUse.SdCard, "is recording to its SD card", "Wait until that has ended, then connect again.")]
    public void After_a_drop_with_the_board_in_use_the_phone_says_so_and_when_to_connect(
        OtherProgramUse use, string state, string advice)
    {
        var first = NewDevice(out _);
        Connect(first);

        first.LostToOtherProgram = use;
        first.DetachCore();
        first.RaisePropertyChanged(nameof(AbstractStreamingDevice.IsConnected));

        Assert.Equal($"{first.ShortLabel} {state}. {advice}", _shell.Status);
        Assert.Equal(advice, _shell.PlotPlaceholderDetail);
    }

    /// <summary>
    /// The board took the connection and gave no clear answer. The status warns, and the plot card
    /// says what to do when no other program uses the board (#1262).
    /// </summary>
    [Fact]
    public void After_a_drop_with_no_clear_answer_the_phone_warns_and_says_what_to_do()
    {
        var first = NewDevice(out _);
        Connect(first);

        first.LostToOtherProgram = OtherProgramUse.Possible;
        first.DetachCore();
        first.RaisePropertyChanged(nameof(AbstractStreamingDevice.IsConnected));

        Assert.Equal(
            $"{first.ShortLabel} gave no clear answer. Another program can be using it. " +
            "If you restart it now, that program gets no more data.",
            _shell.Status);
        Assert.Equal(
            "If no other program uses the device, tap Scan to reconnect. If it does not connect, " +
            "switch the device off and then on, wait 30 s, and scan again.",
            _shell.PlotPlaceholderDetail);
    }

    /// <summary>
    /// #1439: a device with its own power goes on with the log on its SD card without the cable. The
    /// phone said nothing about the log, at the loss and at the next connect.
    /// </summary>
    [Fact]
    public void After_a_drop_during_a_log_to_the_device_the_phone_says_where_the_log_is()
    {
        var first = NewDevice(out _);
        Connect(first);
        _shell.IsLoggingToDevice = true;

        first.DetachCore();
        first.RaisePropertyChanged(nameof(AbstractStreamingDevice.IsConnected));
        Assert.Equal(
            $"Lost connection to {first.ShortLabel} while it logged to its SD card. Tap Scan to reconnect and get the log.",
            _shell.Status);

        Connect(NewDevice(out _));
        Assert.EndsWith(DeviceLostNotice.SdCardLogEndedText, _shell.Status, StringComparison.Ordinal);

        // Only the next connect says it.
        _shell.DisconnectCommand.Execute(null);
        Connect(NewDevice(out _));
        Assert.DoesNotContain("log", _shell.Status, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Back destroys the shell on Android, and the process stays: the next shell gets the set too.</summary>
    [Fact]
    public void A_new_shell_gets_the_set_that_the_old_shell_kept()
    {
        Connect(NewDevice(out _));
        Select(1);
        _shell.Dispose();

        var next = NewShell();
        NewDevice(out _).AdoptInto(next);

        Assert.Equal([1], next.Channels.Where(t => t.IsSelected).Select(t => t.Index));
    }

    /// <summary>A board that the user cleared comes back cleared, as on the desktop.</summary>
    [Fact]
    public void A_board_that_left_with_no_input_comes_back_with_none()
    {
        Connect(NewDevice(out _));
        _shell.SelectNoChannelsCommand.Execute(null);

        _shell.DisconnectCommand.Execute(null);
        Connect(NewDevice(out _));

        Assert.Empty(SelectedInPicker());
    }

    /// <summary>The first connect of a board in a run, and a different board, keep the all-inputs default (#838).</summary>
    [Fact]
    public void A_different_board_gets_the_default()
    {
        Connect(NewDevice(out _));
        Select(0);
        _shell.DisconnectCommand.Execute(null);

        Connect(NewDevice(out _, serial: "SHELL-1200-OTHER"));

        Assert.Equal([0, 1, 2, 3], SelectedInPicker());
    }

    /// <summary>
    /// Core holds the restore behind another operation, so the inputs are not active yet. A board
    /// that leaves in that window keeps the set it was getting, not an empty one.
    /// </summary>
    [Fact]
    public async Task A_board_that_leaves_while_its_restore_is_held_keeps_the_set()
    {
        Connect(NewDevice(out _));
        Select(2);
        _shell.DisconnectCommand.Execute(null);

        var held = NewDevice(out var heldCore);
        var release = await HoldTheDeviceAsync(heldCore);
        try
        {
            Connect(held);
            Assert.Empty(SelectedInPicker());
            _shell.DisconnectCommand.Execute(null);
        }
        finally
        {
            await release();
        }

        Connect(NewDevice(out _));

        Assert.Equal([2], SelectedInPicker());
    }

    /// <summary>
    /// The default landed late, and then the Channels tab turned one input off. The set to give back
    /// is the one the user made, although the window of the default is not over.
    /// </summary>
    [Fact]
    public async Task An_input_turned_off_after_the_default_landed_stays_off_at_the_next_connect()
    {
        var held = NewDevice(out var heldCore);
        var release = await HoldTheDeviceAsync(heldCore);
        var landed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Connect(held);
            _shell.Channels[^1].PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ChannelToggle.IsSelected) && _shell.Channels[^1].IsSelected) { landed.TrySetResult(); }
            };
        }
        finally
        {
            await release();
        }
        await landed.Task.WaitAsync(Patience);

        held.RemoveChannel(held.DataChannels.Single(c => c.Type == ChannelType.Analog && c.Index == 1));
        Assert.Equal([0, 2, 3], SelectedInPicker());
        _shell.DisconnectCommand.Execute(null);
        Connect(NewDevice(out _));

        Assert.Equal([0, 2, 3], SelectedInPicker());
    }

    /// <summary>
    /// Start tapped while the restore is held waits for it, as for the default, and then streams
    /// the restored set only.
    /// </summary>
    [Fact]
    public async Task Start_tapped_before_the_restore_lands_streams_the_restored_set()
    {
        Connect(NewDevice(out _));
        Select(1, 2);
        _shell.DisconnectCommand.Execute(null);

        var held = NewDevice(out var heldCore);
        var release = await HoldTheDeviceAsync(heldCore);
        try
        {
            Connect(held);
            _shell.StreamToggleCommand.Execute(null);
            Assert.False(_shell.IsStreaming, "Start streamed a set the restore had not turned on yet.");
        }
        finally
        {
            await release();
        }

        await Eventually.True(() => _shell.IsStreaming);
        Assert.Equal(["AI1", "AI2"], _shell.Series.Select(s => s.Name));
    }

    /// <summary>
    /// Review of PR #1204: a digital input alone, held by Core at the reconnect. Start waits for it
    /// although no picker box changes (DI0 has none, and AI0 has the same number), and streams it
    /// when it lands.
    /// </summary>
    [Fact]
    public async Task Start_tapped_before_a_held_digital_input_lands_streams_it()
    {
        Connect(NewDevice(out _));
        SelectDigitalOnly(0);
        _shell.DisconnectCommand.Execute(null);

        var held = NewDevice(out var heldCore);
        var release = await HoldTheDeviceAsync(heldCore);
        try
        {
            Connect(held);
            _shell.StreamToggleCommand.Execute(null);
            Assert.False(_shell.IsStreaming, "Start streamed a set the restore had not turned on yet.");
            Assert.Equal("Turning on the channels. Streaming starts when they are on.", _shell.Status);
        }
        finally
        {
            await release();
        }

        // The start sets the status last.
        await Eventually.True(() => _shell.IsStreaming && _shell.Status.StartsWith("Streaming", StringComparison.Ordinal));
        Assert.StartsWith("Streaming 1 channel @", _shell.Status, StringComparison.Ordinal);
        Assert.Equal([(ChannelType.Digital, 0)], ActiveChannels(held));
    }

    /// <summary>Review of PR #1204: a board that leaves while Core holds a digital input keeps that input.</summary>
    [Fact]
    public async Task A_board_that_leaves_while_a_digital_input_is_held_keeps_it()
    {
        Connect(NewDevice(out _));
        SelectDigitalOnly(0);
        _shell.DisconnectCommand.Execute(null);

        var held = NewDevice(out var heldCore);
        var release = await HoldTheDeviceAsync(heldCore);
        try
        {
            Connect(held);
            Assert.Empty(ActiveChannels(held));
            _shell.DisconnectCommand.Execute(null);
        }
        finally
        {
            await release();
        }

        var third = NewDevice(out _);
        Connect(third);
        await Eventually.True(() => ActiveChannels(third).Length == 1);
        Assert.Equal([(ChannelType.Digital, 0)], ActiveChannels(third));
    }

    /// <summary>An active profile that applies when the board connects again (#829) wins over the remembered set.</summary>
    [Fact]
    public async Task An_active_profile_wins_over_the_remembered_set()
    {
        Connect(NewDevice(out _));
        Select(0, 1);
        _shell.SampleRate = 10;
        var before = LoggingManager.Instance.SubscribedProfiles.ToList();
        ProfilesTab.NewProfileName = "AI0 and AI1";
        ProfilesTab.SaveCurrentSettingsCommand.Execute(null);
        var profile = LoggingManager.Instance.SubscribedProfiles.Except(before).Single();
        await ProfilesTab.ActivateProfileCommand.ExecuteAsync(profile);

        Select(3);
        _shell.DisconnectCommand.Execute(null);
        Connect(NewDevice(out _));

        Assert.Equal([0, 1], SelectedInPicker());
    }

    /// <summary>
    /// The logger kept AI1 of the first connection, and that object says it is on for ever. The next
    /// recording then listed AI1, which was off, with no samples.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_a_reconnect_a_recording_lists_only_the_inputs_that_are_on(bool byDrop)
    {
        RecordToTheAppsDatabase();
        var first = NewDevice(out _);
        Connect(first);
        Select(0, 1);
        Assert.Equal(["AI0", "AI1"], await RecordAsync());

        if (byDrop)
        {
            first.DetachCore();
            first.RaisePropertyChanged(nameof(AbstractStreamingDevice.IsConnected));
        }
        else
        {
            _shell.DisconnectCommand.Execute(null);
        }

        Connect(NewDevice(out _));
        Select(0);

        Assert.Equal(["AI0"], await RecordAsync());
    }

    /// <summary>
    /// A connect that ends after its shell closed is released too. It must not take the channels from
    /// a newer shell that is connected to the same board.
    /// </summary>
    [Fact]
    public void A_late_connect_of_a_closed_shell_leaves_the_channels_of_the_new_shell()
    {
        var closed = NewShell();
        closed.Dispose();
        var device = NewDevice(out _);
        Connect(device);
        var ai0 = device.DataChannels.First(c => c is { Type: ChannelType.Analog, Index: 0 });
        LoggingManager.Instance.Subscribe(ai0);

        NewDevice(out _).AdoptInto(closed);

        Assert.Contains(LoggingManager.Instance.SubscribedChannels, c => ReferenceEquals(c, ai0));
        _shell.DisconnectCommand.Execute(null);
        Assert.DoesNotContain(LoggingManager.Instance.SubscribedChannels, c => ReferenceEquals(c, ai0));
    }

    private static IDbContextFactory<LoggingContext> Contexts =>
        Daqifi.Desktop.App.ServiceProvider!.GetRequiredService<IDbContextFactory<LoggingContext>>();

    /// <summary>The app's own recorder, with a writer that the test takes away again.</summary>
    private void RecordToTheAppsDatabase()
    {
        _writer = new DatabaseLogger(Contexts);
        _shell.Recorder = new LoggingManagerStreamRecorder(
            () => LoggingManager.Instance, () => Contexts, _ => _writer, Patience);
        _shell.RecordStream = true;
    }

    /// <summary>Starts and stops a recording, and returns the channels that its session lists.</summary>
    private async Task<string[]> RecordAsync()
    {
        _shell.StreamToggleCommand.Execute(null);
        await Eventually.True(() => _shell.IsStreaming && !_shell.IsStartingStream);
        Assert.True(_shell.IsRecording, _shell.Status);
        var session = LoggingManager.Instance.Session.ID;
        await using var context = await Contexts.CreateDbContextAsync();
        var board = await context.SessionDeviceMetadata.SingleAsync(m => m.LoggingSessionID == session);
        _shell.StreamToggleCommand.Execute(null);
        await _shell.RecordingSaveTask.WaitAsync(Patience);
        return board.ReadChannels().Select(c => c.Name).Order().ToArray();
    }

    private ProfilesPaneViewModel ProfilesTab => _profilesTab ??= new ProfilesPaneViewModel();

    private MobileShellViewModel NewShell()
    {
        var shell = new MobileShellViewModel
        {
            StreamingFrequencyMemory = TestSettings.Private(),
            ChannelSets = _memory,
            PostToUiThread = action => action(),
            WatchdogClock = new ManualClock(),
        };
        _shells.Add(shell);
        return shell;
    }

    private ShellTestDevice NewDevice(out CoreStreamingDevice core, string serial = Serial)
    {
        var transport = new CapturingTransport();
        core = new TestCoreDevice("core", transport, NullLogger.Instance);
        _cores.Add((transport, core));
        core.Connect();
        core.PopulateChannelsFromStatus(new DaqifiOutMessage
        {
            AnalogInPortNum = AnalogPorts,
            AnalogInRes = 65535,
            DigitalPortNum = DigitalPorts,
        });

        var device = new ShellTestDevice("Reconnect test device");
        device.Metadata = device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        device.AttachCore(core);
        device.SyncFromCore(core);
        device.DeviceSerialNo = serial;   // after the sync, which takes Core's (empty) serial
        foreach (var channel in device.DataChannels) { channel.DeviceSerialNo = serial; }
        return device;
    }

    /// <summary>Connects <paramref name="device"/> and returns its own transport.</summary>
    private CapturingTransport Connect(ShellTestDevice device)
    {
        device.AdoptInto(_shell);
        _connected = device;
        Assert.Equal(AnalogPorts, _shell.Channels.Count);
        return _cores[^1].Transport;
    }

    private void Select(params int[] indexes)
    {
        _shell.SelectNoChannelsCommand.Execute(null);
        foreach (var index in indexes) { _shell.Channels[index].IsSelected = true; }
        Assert.Equal(indexes, SelectedInPicker());
    }

    /// <summary>Turns every analog input off and digital input <paramref name="index"/> on, as the Channels tab does.</summary>
    private void SelectDigitalOnly(int index)
    {
        _shell.SelectNoChannelsCommand.Execute(null);
        var device = _connected!;
        device.AddChannel(device.DataChannels.Single(c => c.Type == ChannelType.Digital && c.Index == index));
        Assert.Equal([(ChannelType.Digital, index)], ActiveChannels(device));
    }

    private static (ChannelType Type, int Index)[] ActiveChannels(ShellTestDevice device) =>
        device.DataChannels.ToList().Where(c => c.IsActive).Select(c => (c.Type, c.Index)).ToArray();

    private int[] SelectedInPicker() =>
        _shell.Channels.Where(t => t.IsSelected).Select(t => t.Index).ToArray();

    /// <summary>Holds <paramref name="core"/> with an exclusive operation, the kind Core parks other commands behind.</summary>
    /// <returns>A call that ends the hold and waits for the operation to finish.</returns>
    private static async Task<Func<Task>> HoldTheDeviceAsync(CoreStreamingDevice core)
    {
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = core.RunExclusiveAsync(async _ =>
        {
            holding.TrySetResult();
            await release.Task.ConfigureAwait(false);
        });
        await holding.Task.WaitAsync(Patience);
        return async () =>
        {
            release.TrySetResult();
            await operation.WaitAsync(Patience);
        };
    }
}
