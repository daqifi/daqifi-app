using System.Diagnostics;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Daqifi.SignalLab;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Assistant;

// What changes something in the app or on a board.
internal sealed partial class AssistantTools
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(20);

    /// <summary>A board has to answer a start in this time, and then send its first sample.</summary>
    private static readonly TimeSpan StartWait = TimeSpan.FromSeconds(20);

    /// <summary>The live view starts again after each change of the channels, and nothing else can start until it did.</summary>
    private Task SettleAsync(CancellationToken stop) => UntilAsync(() => !shell.IsStartingRun, StartWait, stop);

    private void ThrowIfRecording()
    {
        if (shell.IsRecording || shell.IsStartingRun) { throw new AssistantRefusal(access.OwnsRecording ? "A recording runs. Stop it first with stop_recording." : "The person records now. Wait until they stop it, or ask them."); }
        if (shell.IsLogging && !shell.IsPreviewing) { throw new AssistantRefusal("A board logs to its SD card now. The person has to stop that first."); }
    }

    private static async Task<bool> UntilAsync(Func<bool> condition, TimeSpan limit, CancellationToken stop)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > limit) { return false; }
            await Task.Delay(Tick, stop);
        }

        return true;
    }

    // Channels, rate and names

    public Task<object> SetChannelsAsync(SetChannelsArgs args) => OnUi<object>(async () =>
    {
        access.ThrowIfBusy();
        await SettleAsync(CancellationToken.None);
        ThrowIfRecording();
        var all = LiveChannels();
        var on = (args.On ?? []).Select(id => FindLive(id, all)).ToList();
        var off = (args.Off ?? []).Select(id => FindLive(id, all)).ToList();
        if (on.Count + off.Count == 0) { throw new AssistantRefusal("Give 'on', 'off' or both."); }
        if (on.Intersect(off).FirstOrDefault() is { } both) { throw new AssistantRefusal($"{both.Id} is in 'on' and in 'off'."); }
        if (on.Concat(off).FirstOrDefault(c => c.Channel.IsOutput) is { } output) { throw new AssistantRefusal($"{output.Id} is an output. Use set_digital_output."); }
        Switch(on, off);
        await SettleAsync(CancellationToken.None);
        return new ChannelList([.. LiveChannels().Where(c => c.Channel.IsActive).Select(Brief)]);
    });

    private static ChannelInfo Brief(LiveChannel c) => new()
    {
        Id = c.Id, Name = c.Channel.Name, Board = DeviceLabels.For(c.Device), Input = c.Channel.PhysicalName,
        Kind = $"{(c.Channel.Type == ChannelType.Digital ? "digital" : "analog")}_{(c.Channel.IsOutput ? "output" : "input")}", IsOn = c.Channel.IsActive, Unit = c.Unit,
    };

    /// <summary>The same as a click on each tile of the Channels tab. A live view starts again with the new channels.</summary>
    private void Switch(IEnumerable<LiveChannel> on, IEnumerable<LiveChannel> off)
    {
        var (add, remove) = (on.Where(c => !c.Channel.IsActive).ToList(), off.Where(c => c.Channel.IsActive).ToList());
        if (add.Count + remove.Count == 0) { return; }
        ChangeBoards(() =>
        {
            foreach (var c in remove)
            {
                LoggingManager.Instance.Unsubscribe(c.Channel);
                c.Device.RemoveChannel(c.Channel);
            }

            foreach (var c in add)
            {
                c.Device.AddChannel(c.Channel);
                LoggingManager.Instance.Subscribe(c.Channel);
            }
        });
        if (add.FirstOrDefault(c => !c.Channel.IsActive) is { } refused) { throw new AssistantRefusal($"The board did not turn {refused.Id} on."); }
    }

    private void ChangeBoards(Action change)
    {
        if (shell.IsPreviewing || ((IChannelSelectionHost)shell).IsPreviewWaitingForInput) { shell.RestartPreview(change); }
        else { change(); }
    }

    public Task<object> SetSampleRateAsync(SampleRateArgs args) => OnUi<object>(async () =>
    {
        access.ThrowIfBusy();
        await SettleAsync(CancellationToken.None);
        ThrowIfRecording();
        SetRate(args.SampleRateHz, args.Board is null && shell.ConnectedDevices.Count > 0 ? [.. shell.ConnectedDevices] : [FindBoard(args.Board)]);
        await SettleAsync(CancellationToken.None);
        return Describe(shell.ConnectedDevices);
    });

    private static ChannelValues Describe(IEnumerable<IStreamingDevice> boards) =>
        new([.. boards.Select(d => new ChannelValue(DeviceLabels.For(d), d.StreamingFrequency, "Hz"))], "The sample rate of each board. With many channels a board can lower it at the start.");

    private void SetRate(int hz, IReadOnlyList<IStreamingDevice> boards)
    {
        if (boards.FirstOrDefault(b => hz < 1 || hz > b.MaxStreamingFrequency) is { } cannot) { throw new AssistantRefusal($"{DeviceLabels.For(cannot)} can do 1 to {cannot.MaxStreamingFrequency} Hz."); }
        if (boards.All(b => b.StreamingFrequency == hz)) { return; }
        ChangeBoards(() =>
        {
            foreach (var board in boards)
            {
                board.StreamingFrequency = hz;
                shell.StreamingFrequencyMemory.RememberStreamingFrequency(board.DeviceSerialNo, board.StreamingFrequency);
            }
        });
    }

    public Task<object> LabelChannelAsync(LabelArgs args, CancellationToken cancellationToken) => Work("Name a channel", async work =>
    {
        await SettleAsync(work.Stop.Token);
        ThrowIfRecording();
        var channel = FindLive(args.Channel, LiveChannels());
        var name = CleanName(args.Name);
        if (LiveChannels().Any(c => c.Device == channel.Device && c != channel && c.Channel != channel.Channel && string.Equals(c.Channel.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new AssistantRefusal($"Another channel of this board has the name '{name}'.");
        }

        var old = channel.Channel.Name;
        if (old != channel.Channel.PhysicalName && old != name)
        {
            await access.AskAsync(work, new AssistantQuestion("Replace a channel name?", [$"{channel.Channel.PhysicalName} of {DeviceLabels.For(channel.Device)} has the name \"{old}\".", $"It gets the name \"{name}\"."], "REPLACE", false));
            ThrowIfRecording();
        }

        channel.Channel.Name = name;
        return ($"{channel.Channel.PhysicalName} has the name '{name}' now.", null);
    }, cancellationToken);

    // Live view and recording

    public Task<object> StartLiveViewAsync(CancellationToken cancellationToken) => Work("Start the live view", async work =>
    {
        await SettleAsync(work.Stop.Token);
        if (shell.IsPreviewing || shell.IsRecording) { return ("Live values show already.", null); }
        ThrowIfRecording();
        ThrowIfNoInput();
        shell.CloseDrawers();
        shell.SelectedIndex = DaqifiViewModel.LiveGraphTabIndex;
        shell.StartLiveViewCommand.Execute(null);
        await WaitForSamplesAsync(() => shell.IsPreviewing, work.Stop.Token);
        return ("The live view runs.", null);
    }, cancellationToken);

    private void ThrowIfNoInput()
    {
        if (shell.ConnectedDevices.Count == 0) { throw new AssistantRefusal(NoBoard); }
        if (!LoggingManager.Instance.SubscribedChannels.Any(StreamedInputs.IsStreamedInput)) { throw new AssistantRefusal("No input is on. Turn one on with set_channels."); }
    }

    private async Task WaitForSamplesAsync(Func<bool> isRunning, CancellationToken stop)
    {
        if (!await UntilAsync(() => !shell.IsStartingRun, StartWait, stop) || !isRunning()) { throw new AssistantRefusal("It did not start. DAQiFi shows the person why."); }
        if (!await UntilAsync(() => !shell.IsWaitingForFirstSample || !isRunning(), StartWait, stop)) { throw new AssistantRefusal("It started, but no sample came. Ask the person to look at the connection of the board."); }
        if (!isRunning()) { throw new AssistantRefusal("It stopped before the first sample."); }
    }

    public Task<object> StopLiveViewAsync(CancellationToken cancellationToken) => Work("Stop the live view", async work =>
    {
        await SettleAsync(work.Stop.Token);
        if (shell.IsRecording) { throw new AssistantRefusal("A recording runs. Use stop_recording."); }
        if (shell.IsPreviewing) { shell.IsLogging = false; }
        return ("The live view is off.", null);
    }, cancellationToken);

    public Task<object> StartRecordingAsync(StartRecordingArgs args, CancellationToken cancellationToken) => Work("Start a recording", async work =>
    {
        var name = args.Name is { } given ? CleanName(given) : null;
        await SettleAsync(work.Stop.Token);
        ThrowIfRecording();
        ThrowIfNoInput();
        var session = await StartRecordingAsync(name, work.Stop.Token);
        return ($"Recording {session.ID} runs, until stop_recording.", null);
    }, cancellationToken);

    private async Task<LoggingSession> StartRecordingAsync(string? name, CancellationToken stop)
    {
        if (shell.IsLogToDeviceMode) { throw new AssistantRefusal("The app is set to log to the SD card. Ask the person to change that to 'Stream to App' on Live Graph."); }
        if (!shell.CanToggleRecording) { throw new AssistantRefusal("DAQiFi cannot record now. Ask the person to look at the app."); }
        shell.CloseDrawers();
        shell.SelectedIndex = DaqifiViewModel.LiveGraphTabIndex;
        shell.IsRecording = true;
        try
        {
            if (!await UntilAsync(() => !shell.IsStartingRun, StartWait, stop) || !shell.IsRecording || LoggingManager.Instance.Session is not { } session)
            {
                throw new AssistantRefusal("The recording did not start. DAQiFi shows the person why.");
            }

            access.TakeRecording();
            await WaitForSamplesAsync(() => shell.IsRecording, stop);
            if (name is not null)
            {
                session.Name = name;
                await LoggingManager.Instance.PersistSessionNameAsync(session, name, CancellationToken.None);
            }

            return session;
        }
        catch
        {
            // Also a STOP that came while it started: nobody knew then that the recording is the assistant's.
            shell.IsRecording = false;
            throw;
        }
    }

    /// <summary>Stops and saves the recording that runs, and gives it as the list has it. Null when it had no samples.</summary>
    private async Task<LoggingSession?> SaveRecordingAsync(LoggingSession session)
    {
        if (shell.IsRecording && LoggingManager.Instance.Session == session) { shell.IsRecording = false; }
        await Task.WhenAny(LoggingManager.Instance.LastSessionSave, Task.Delay(TimeSpan.FromSeconds(30)));
        // Without a token: the recording is saved also after a STOP.
        await UntilAsync(() => Listed() is not null, TimeSpan.FromSeconds(2), CancellationToken.None);
        return Listed();

        LoggingSession? Listed() => shell.LoggedData.LoggingSessions.FirstOrDefault(s => s.ID == session.ID && s.RecordingId == session.RecordingId);
    }

    public Task<object> StopRecordingAsync(CancellationToken cancellationToken) => Work("Stop a recording", async work =>
    {
        if (!shell.IsRecording || LoggingManager.Instance.Session is not { } session) { throw new AssistantRefusal("No recording runs."); }
        if (!access.OwnsRecording)
        {
            await access.AskAsync(work, new AssistantQuestion("Stop your recording?", ["The recording that you started stops, and the app saves it."], "STOP RECORDING", false));
            if (!shell.IsRecording || LoggingManager.Instance.Session != session) { throw new AssistantRefusal("The recording ended before the answer."); }
        }

        var saved = await SaveRecordingAsync(session);
        return saved is null
            ? ("The recording stopped, but it had no samples, so the app did not keep it.", null)
            : ($"The recording stopped. It is recording {saved.ID}.", new TestRun { Recording = Describe(saved) });
    }, cancellationToken);

    public Task<object> AddMarkAsync(MarkArgs args) => OnUi<object>(() =>
    {
        if (!shell.IsRecording) { throw new AssistantRefusal("No recording runs."); }
        return new MarkResult(Mark(args.Name is { } name ? CleanName(name) : null) ?? throw new AssistantRefusal("No sample came yet. Try again in a second."));
    });

    private string? Mark(string? name)
    {
        if (LoggingManager.Instance.AddMark(name) is not { } mark) { return null; }
        shell.Plotter?.AddMark(mark);
        return mark.Name;
    }

    // Pages

    public Task<object> ShowRecordingAsync(RecordingArgs args) => OnUi<object>(async () =>
    {
        var session = SessionOf(args.RecordingId);
        shell.CloseDrawers();
        await shell.OpenImportedSessionAsync(session);
        return new RecordingList([Describe(session)], 1);
    });

    public Task<object> ShowPageAsync(ShowPageArgs args) => OnUi<object>(() =>
    {
        shell.CloseDrawers();
        switch (args.Page)
        {
            case AppPage.LiveGraph: shell.SelectedIndex = DaqifiViewModel.LiveGraphTabIndex; break;
            case AppPage.LoggedData: shell.SelectedIndex = DaqifiViewModel.LoggedDataTabIndex; break;
            case AppPage.Channels: shell.SelectedIndex = DaqifiViewModel.ChannelsTabIndex; break;
            case AppPage.Devices: shell.SelectedIndex = DaqifiViewModel.DevicesTabIndex; break;
            case AppPage.Profiles: shell.SelectedIndex = DaqifiViewModel.DevicesTabIndex + 1; break;
            case AppPage.Settings: shell.IsAppSettingsOpen = true; break;
            case AppPage.Firmware: shell.ShowFirmwareSection(FindBoard(args.Board)); break;
            case AppPage.Network: shell.ShowNetworkSection(FindBoard(args.Board)); break;
        }

        return new MarkResult("The page is open.");
    });

    public Task<object> ShowConnectWindowAsync() => OnUi<object>(() =>
    {
        // Not awaited: it ends when the person closes the window.
        if (shell.ShowConnectionDialogCommand.CanExecute(null)) { shell.ShowConnectionDialogCommand.Execute(null); }
        return new MarkResult("The window is open. Tell the person to choose their board, and then call get_app_status.");
    });

    public Task<object> ConnectDemoAsync(CancellationToken cancellationToken) => Work("Connect the demo board", async work =>
    {
        if (shell.ConnectedDevices.Any(d => d is Demo.DemoDevice)) { return ("The demo board is connected already.", null); }
        await SettleAsync(work.Stop.Token);
        ThrowIfRecording();
        await shell.TryDemoCommand.ExecuteAsync(null);
        if (!await UntilAsync(() => shell.ConnectedDevices.Any(d => d is Demo.DemoDevice), StartWait, work.Stop.Token)) { throw new AssistantRefusal("The demo board did not start."); }
        await WaitForSamplesAsync(() => shell.IsPreviewing, work.Stop.Token);
        return ("The demo board is connected, and the live view runs. Its signals are simulated.", null);
    }, cancellationToken);

    // Alarms

    public Task<object> AddAlarmAsync(AddAlarmArgs args) => OnUi<object>(() =>
    {
        var (kind, level) = KindOf(args.Above, args.Below);
        var channel = FindLive(args.Channel, LiveChannels());
        if (!double.IsFinite(level) || !(args.Hysteresis >= 0)) { throw new AssistantRefusal("The level must be a number, and the hysteresis 0 or more."); }
        // The alarms know a channel by the signal of the graph, and only a channel that is on has one.
        var signal = Alarms.Signals.FirstOrDefault(s => ReferenceEquals(s.Source, channel.Channel))
            ?? throw new AssistantRefusal($"Turn {channel.Id} on first with set_channels. An alarm needs an analog input that is on.");
        Alarms.Add(new AlarmDefinition(signal.Identity, signal.Name, kind, level, args.Hysteresis));
        return new AlarmList([Describe(Alarms.Alarms[^1], Alarms.Alarms.Count - 1)]);
    });

    public Task<object> DeleteAlarmAsync(DeleteAlarmArgs args, CancellationToken cancellationToken) => Work("Delete an alarm", async work =>
    {
        var alarm = Alarms.Alarms.Where((a, i) => Describe(a, i).AlarmId == args.AlarmId).FirstOrDefault() ?? throw new AssistantRefusal($"There is no alarm '{args.AlarmId}'. Call list_alarms.");
        List<string> lines = [$"The alarm of {alarm.Name}, {alarm.LimitInText}."];
        if (alarm.Actions.Length > 0) { lines.Add($"It does this: {alarm.Actions}."); }
        await access.AskAsync(work, new AssistantQuestion("Delete an alarm?", lines, "DELETE", true));
        Alarms.Remove(alarm);
        return ("The alarm is deleted.", null);
    }, cancellationToken);

    // Delete

    public Task<object> DeleteRecordingAsync(RecordingArgs args, CancellationToken cancellationToken) => Work("Delete a recording", async work =>
    {
        var session = SessionOf(args.RecordingId);
        List<string> lines = [session.Name, $"Started {session.SessionStartDisplay}{(session.HasDurationDisplay ? $", {session.DurationDisplay} long" : string.Empty)}", "You cannot get it back."];
        await access.AskAsync(work, new AssistantQuestion("Delete a recording?", lines, "DELETE", true));
        await shell.LoggedData.DeleteConfirmedAsync(session);
        return shell.LoggedData.LoggingSessions.Any(s => s.RecordingId == session.RecordingId)
            ? throw new AssistantRefusal("The recording was not deleted. DAQiFi shows the person why.")
            : ("The recording is deleted.", null);
    }, cancellationToken);

    // Outputs

    /// <summary>The output, if the app may switch it. An input is never made an output here.</summary>
    private PlannedOutput FindOutput(string id, IReadOnlyList<LiveChannel> all)
    {
        var found = FindLive(id, all);
        if (found.Channel is not DigitalChannel pin) { throw new AssistantRefusal($"{found.Id} is not digital."); }
        if (!pin.IsOutput) { throw new AssistantRefusal($"{found.Id} is an input. Only the person can make it an output, on the Channels tab. Ask them, because something can drive this pin."); }
        if (pin.IsPwmEnabled) { throw new AssistantRefusal($"{found.Id} gives PWM. Ask the person to turn that off first."); }
        if (Alarms.Alarms.FirstOrDefault(a => a.IsOn && a.Definition.Output is { } output && output.Pin == AlarmOutputs.KeyOf(pin)) is { } alarm) { throw new AssistantRefusal($"The alarm of {alarm.Name} switches {found.Id}. Two must not switch one output."); }
        return new PlannedOutput(found.Id, pin, found.Device);
    }

    /// <summary>An output of one board. Another board in its place is another output, also with the same name and pin.</summary>
    private sealed record PlannedOutput(string Id, DigitalChannel Pin, IStreamingDevice Device)
    {
        /// <summary>For a question: two boards have pins with the same names.</summary>
        public string Name { get; } = $"{(Pin.Name == Pin.PhysicalName ? Pin.Name : $"{Pin.Name} ({Pin.PhysicalName})")} of {DeviceLabels.For(Device)}";

        public bool IsSameAs(PlannedOutput other) => ReferenceEquals(Pin, other.Pin) && ReferenceEquals(Device, other.Device);

        public bool CanSwitch => Pin.IsOutput && !Pin.IsPwmEnabled;
    }

    public Task<object> SetOutputAsync(SetOutputArgs args, CancellationToken cancellationToken) => Work("Switch an output", async work =>
    {
        var output = FindOutput(args.Output, LiveChannels());
        await access.AskAsync(work, new AssistantQuestion("Switch an output?",
            [$"{output.Name} goes to {Written(args.Level)} now.", $"It goes to {Written(args.LevelAfter)} when you press STOP or the assistant disconnects."], $"SET {Written(args.Level)}", false));
        // The yes is for this board. The person can have changed the pin or the board during the question.
        if (!FindOutput(args.Output, LiveChannels()).IsSameAs(output)) { throw new AssistantRefusal(BoardsChanged); }
        await ReadBackAsync([output], work.Stop.Token);
        // A STOP during that wait ended the access, so the output must not switch after it.
        work.Stop.Token.ThrowIfCancellationRequested();
        if (!FindOutput(args.Output, LiveChannels()).IsSameAs(output)) { throw new AssistantRefusal(BoardsChanged); }
        var isHigh = args.Level == OutputLevel.High;
        if (!access.Outputs.Set(output.Pin, isHigh, args.LevelAfter == OutputLevel.High, output.Name)) { throw new AssistantRefusal($"{output.Name} did not switch: the board is gone."); }
        return await access.Outputs.HasLevelAsync(output.Pin, isHigh, AssistantOutputs.AnswerTime) switch
        {
            true => ($"{output.Name} is {Written(args.Level)}. The board confirmed it.", null),
            null => throw new AssistantRefusal($"Something else switched {output.Name} just after this."),
            false => throw new AssistantRefusal($"The app sent {Written(args.Level)} to {output.Name}, and the board did not confirm it. The output can be HIGH or LOW. Tell the person to check what is connected to it."),
        };
    }, cancellationToken);

    /// <summary>
    /// Makes sure that the app can read these outputs back. A stream has the levels only while a digital channel of the board
    /// is on, and a board answers no question while it streams.
    /// </summary>
    private async Task ReadBackAsync(IEnumerable<PlannedOutput> outputs, CancellationToken stop)
    {
        var off = outputs.GroupBy(o => o.Device).Where(b => !b.Key.DataChannels.ToList().Exists(c => c.Type == ChannelType.Digital && c.IsActive))
            .Select(b => b.First()).ToList();
        if (off.Count == 0) { return; }
        await SettleAsync(stop);
        if (shell.IsLogging && !shell.IsPreviewing) { throw new AssistantRefusal($"The app cannot read {off[0].Name} back while this recording runs, because no digital channel of its board is on. Wait until the recording ends."); }
        Switch([.. off.Select(o => new LiveChannel(o.Id, o.Pin, o.Device))], []);
        await SettleAsync(stop);
    }

    private const string BoardsChanged = "The boards changed during the question, so nothing was done. Look at the channels again.";
}
