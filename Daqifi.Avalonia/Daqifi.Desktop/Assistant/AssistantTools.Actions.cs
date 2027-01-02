using Daqifi.Desktop.Common.Loggers;
using System.Diagnostics;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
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

    // A test

    private sealed record PlannedStep(double At, PlannedOutput Output, OutputLevel Level);

    private sealed record Plan(
        string Name, IReadOnlyList<LiveChannel> Inputs, double Seconds, IReadOnlyList<PlannedStep> Steps, IReadOnlyDictionary<PlannedOutput, OutputLevel> After, IReadOnlyList<LimitArg> Limits)
    {
        /// <summary>Each thing that the test does, for the question.</summary>
        public IReadOnlyList<string> Lines =>
        [
            $"Record {string.Join(", ", Inputs.Select(c => c.Id))} for {Seconds:0.###} s",
            .. Steps.Select(s => $"At {s.At:0.###} s: {s.Output.Name} goes to {Written(s.Level)}"),
            .. After.Select(a => $"After the test: {a.Key.Name} goes to {Written(a.Value)}"),
            .. Limits.Select(l => $"Passes when {l.Channel} is {RangeOf(l)} {Inputs.First(c => c.Id == l.Channel).Unit}".TrimEnd()),
        ];

        /// <summary>The same plan on the same boards. The text alone does not show a board that another one replaced.</summary>
        public bool IsSameAs(Plan other) =>
            Lines.SequenceEqual(other.Lines)
            && Steps.Zip(other.Steps).All(s => s.First.Output.IsSameAs(s.Second.Output))
            && Inputs.Zip(other.Inputs).All(c => ReferenceEquals(c.First.Channel, c.Second.Channel) && ReferenceEquals(c.First.Device, c.Second.Device));
    }

    private static string RangeOf(LimitArg limit) => (limit.Low, limit.High) switch
    {
        ({ } low, { } high) => $"{low} to {high}",
        ({ } low, null) => $"at least {low}",
        _ => $"at most {limit.High}",
    };

    /// <summary>The recording of a test ends up to this many seconds after the test.</summary>
    private const int EndTime = 3;

    private Plan MakePlan(RunTestArgs args)
    {
        ThrowIfRecording();
        if (!(args.DurationSeconds is >= 1 and <= 3600)) { throw new AssistantRefusal("The time must be 1 to 3600 seconds."); }
        if (args.Channels.Length == 0) { throw new AssistantRefusal("Give the inputs to record."); }
        if (shell.RecordingPlan.Length is { } length && length.TotalSeconds < args.DurationSeconds + EndTime) { throw new AssistantRefusal($"The person set that a recording stops after {shell.RecordingPlan.Summary}. Ask them to change it with the clock button on Live Graph, or make the test at least {EndTime} seconds shorter than that."); }
        var all = LiveChannels();
        var inputs = args.Channels.Select(id => FindLive(id, all)).Distinct().ToList();
        if (inputs.FirstOrDefault(c => c.Channel.IsOutput) is { } output) { throw new AssistantRefusal($"{output.Id} is an output and cannot be recorded. The steps of the outputs get marks in the recording."); }
        var limits = args.Limits ?? [];
        if (limits.Length > 0) { CheckLimits(limits); }
        foreach (var limit in limits)
        {
            var channel = FindLive(limit.Channel, all);
            if (!inputs.Contains(channel)) { throw new AssistantRefusal($"{limit.Channel} has a limit and is not in 'channels'."); }
            if (channel.Channel.Type == ChannelType.Digital) { throw new AssistantRefusal($"{limit.Channel} is digital. A limit needs an analog channel."); }
        }

        var given = args.OutputSteps ?? [];
        if (given.Length > 100) { throw new AssistantRefusal("A test can have 100 steps."); }
        if (given.FirstOrDefault(s => !(s.AtSeconds >= 0 && s.AtSeconds < args.DurationSeconds)) is { } late) { throw new AssistantRefusal($"The step at {late.AtSeconds} s is not in the time of the test."); }
        var steps = given.OrderBy(s => s.AtSeconds).Select(s => new PlannedStep(s.AtSeconds, FindOutput(s.Output, all), s.Level)).ToList();
        foreach (var ofOutput in steps.GroupBy(s => s.Output))
        {
            // A shorter level is over before its board can confirm it, so such a test would never pass.
            var shortest = Math.Max(1, 3.0 / Math.Max(1, ofOutput.Key.Device.StreamingFrequency));
            if (ofOutput.Select(s => s.At).Append(args.DurationSeconds).ToList() is var times && times.Zip(times.Skip(1)).Any(p => p.Second - p.First < shortest - 1e-9))
            {
                throw new AssistantRefusal($"Each step of {ofOutput.Key.Id} must hold for {shortest:0.###} s or longer, also the last one before the end of the test. The app needs this time to read the level back from the board.");
            }
        }

        var after = steps.Select(s => s.Output).Distinct().ToDictionary(o => o, _ => OutputLevel.Low);
        foreach (var level in args.LevelsAfter ?? [])
        {
            var pin = FindOutput(level.Output, all);
            if (!after.ContainsKey(pin)) { throw new AssistantRefusal($"{level.Output} has a level for after the test and no step."); }
            after[pin] = level.Level;
        }

        return new Plan(CleanName(args.Name), inputs, args.DurationSeconds, steps, after, [.. limits.Select(l => l with { Channel = FindLive(l.Channel, all).Id })]);
    }

    public Task<object> RunTestAsync(RunTestArgs args, CancellationToken cancellationToken) => Work($"Run the test {CleanName(args.Name)}", async work =>
    {
        await SettleAsync(work.Stop.Token);
        var plan = MakePlan(args);
        if (plan.Steps.Count > 0)
        {
            await access.AskAsync(work, new AssistantQuestion($"Run the test \"{plan.Name}\"?", plan.Lines, "RUN TEST", false));
            // Anything can have changed during the question, so each thing is looked up again.
            var now = MakePlan(args);
            if (!now.IsSameAs(plan)) { throw new AssistantRefusal(BoardsChanged); }
            plan = now;
        }

        return await RunAsync(plan, work);
    }, cancellationToken);

    /// <summary>If the samples of this input are as long as the test. The clock of the board and the way of its frames can make
    /// them a little shorter.</summary>
    internal static bool IsCovered(IRecording samples, SignalKey input, double seconds)
    {
        var shortest = TimeSpan.FromSeconds(seconds * 0.99 - Math.Min(1, seconds / 4)).Ticks;
        return samples.Read(input, 0, DateTime.MaxValue.Ticks, 1, CancellationToken.None) is { Ticks: [var first, ..] }
            && samples.Read(input, first + shortest, DateTime.MaxValue.Ticks, 1, CancellationToken.None) is { Ticks.Length: > 0 };
    }

    /// <summary>
    /// The step with the time at which its output got the level, on the clock of the recording. A command can take a second or
    /// more over WiFi, so the time of sending does not fit to the inputs.
    /// </summary>
    /// <param name="before">When the output had changed last, right before the command.</param>
    /// <param name="since">The same when the board confirmed the level. Equal when the output had the level already.</param>
    internal static SwitchedOutput WithTime(SwitchedOutput step, DateTime? before, DateTime? since, long origin) =>
        step.IsConfirmed && before is { } old && since is { } time && time != old
            ? step with { SeenAtSeconds = Math.Round((time.Ticks - origin) / (double)TimeSpan.TicksPerSecond, 3) }
            : step;

    private async Task<(string, TestRun?)> RunAsync(Plan plan, AssistantWork work)
    {
        var stop = work.Stop.Token;
        Switch(plan.Inputs, []);
        await SettleAsync(stop);
        await ReadBackAsync(plan.After.Keys, stop);
        var session = await StartRecordingAsync(plan.Name, stop);
        // Now, because a name that the person changes during the test is not the one in the recording.
        var inputs = plan.Inputs.ToDictionary(c => c.Id, c => new RecordedSignal(
            c.Id, new SignalKey(c.Channel.DeviceSerialNo, LoggingManager.Instance.NameInRecording(c.Channel)), DeviceLabels.For(c.Device), c.Channel.Type, c.Unit));
        work.Status = work.Status with { Message = $"The test records as recording {session.ID}. It takes {plan.Seconds:0.###} s." };
        var switched = new List<SwitchedOutput>();
        var changes = new List<(DateTime? Before, DateTime? Since)>();
        var (why, unconfirmed) = (string.Empty, string.Empty);
        // The boards of the outputs too: one that is lost or silent can have left its output on. Each of them sends, because
        // ReadBackAsync turned a digital channel on.
        var boards = plan.Inputs.Select(c => c.Device).Concat(plan.After.Keys.Select(o => o.Device)).Distinct().ToList();
        var silence = new BoardSilence(boards, access.Time);
        try
        {
            // The time of the test starts when each board sends. Two boards do not start at the same moment.
            why = await WaitForStartAsync();
            // It writes first what the recording says when the app closes in the middle.
            if (why.Length == 0) { why = await AssistantTestRunner.RunAsync([.. plan.Steps.Select(s => s.At)], plan.Seconds,
                () => LoggingManager.Instance.PersistTestEndAsync(session, AssistantViewModel.AppClosed), WhyOver, Drive, access.Time, stop); }
            // Without a wait: the outputs get their level for the end at the time that the person allowed, whatever is missing.
            if (why.Length == 0 && silence.IsLate()) { why = "A board sent no data at the end of the test."; }
            if (why.Length == 0 && switched.Find(s => !s.IsConfirmed) is { } open) { why = NotConfirmed(open.Output, open.Level); }
        }
        catch (OperationCanceledException)
        {
            why = access.WhyStopped;
        }
        catch (Exception ex)
        {
            // The outputs and the recording must end as after each other test, so this goes on.
            AppLogger.Instance.Error(ex, "A test of the AI assistant failed.");
            why = "The app had an error. Its log has the details.";
        }

        // Right before the stream ends, so the recording has nothing from after it. The board answers when the stream is over.
        // After a STOP the levels went out already, and this waits for the same answers.
        var released = access.Outputs.ReleaseAsync(plan.After.Keys.Select(o => o.Pin));
        var saved = await SaveRecordingAsync(session);
        // A live view from before the test goes on now. With a silent board it shows nothing, and the app could not ask the
        // board for its levels while it waits for a stream.
        if (silence.IsLate() && shell.IsPreviewing) { shell.IsLogging = false; }
        var left = await released;
        if (why.Length == 0 && left.Count > 0) { why = $"The board did not confirm the level at the end. Possibly still on: {string.Join(", ", left)}."; }
        var run = new TestRun { EndedEarly = why.Length > 0, WhyEarly = why.Length > 0 ? why : null, Outputs = switched, PossiblyStillOn = left };
        if (saved is null) { return ("The test ended and no sample was saved.", run with { EndedEarly = true, WhyEarly = why.Length > 0 ? why : "No sample was saved." }); }
        var opened = await Task.Run(() => Open(saved));
        // Each input by itself: a second board that went on makes the recording long, and the first one can have stopped.
        if (why.Length == 0 && await Task.Run(() => plan.Inputs.FirstOrDefault(c =>
                !IsCovered(opened.Samples, inputs[c.Id].Key, plan.Seconds))) is { } part)
        {
            why = $"The recording does not have {part.Id} for the whole time of the test.";
            run = run with { EndedEarly = true, WhyEarly = why };
        }

        await LoggingManager.Instance.PersistTestEndAsync(saved, why.Length > 0 ? why : null);
        run = run with { Recording = Describe(saved), Outputs = [.. switched.Select((s, i) => WithTime(s, changes[i].Before, changes[i].Since, opened.Origin))] };
        var (measured, test, set) = await Task.Run(() =>
        {
            TestResult? result = null;
            LimitSet? set = null;
            if (plan.Limits.Count > 0)
            {
                // A board that sent nothing is not in the recording. Its limit could not be checked, which is not a pass.
                (LimitArg, RecordedSignal Signal)[] tested = [.. plan.Limits.Select(l => (l, opened.Signals.FirstOrDefault(s => s.Key == inputs[l.Channel].Key) ?? inputs[l.Channel]))];
                set = MakeTest(plan.Name, tested);
                result = Check(opened, set, [.. tested.Select(t => t.Signal)], CancellationToken.None);
                // The lab lets another board of the recording stand in for one that is missing, so it could show another result.
                if (tested.Any(t => !opened.Signals.Contains(t.Signal))) { set = null; }
            }

            return (Measure(opened, opened.Signals, 0, DateTime.MaxValue.Ticks, CancellationToken.None), result, set);
        });
        if (set is not null) { KeepTest(saved, set); }
        run = run with { Measured = measured, Test = test };
        if (stop.IsCancellationRequested) { return ("The person stopped the test. What was recorded is saved.", run); }
        await shell.OpenImportedSessionAsync(saved);
        if (test is not null) { shell.DbLogger.Lab.IsOpen = true; }
        return (why.Length > 0 ? $"The test ended early. {why} What was recorded is saved."
            : test is null ? "The test is done, and DAQiFi shows the recording." : $"The test is done: {test.Verdict}. DAQiFi shows the recording and the limits.", run);

        async Task<string> WaitForStartAsync()
        {
            var hasData = silence.SentSinceNow();
            var start = access.Time.GetTimestamp();
            while (!hasData())
            {
                if (stop.IsCancellationRequested) { return access.WhyStopped; }
                if (WhyOver() is { Length: > 0 } over) { return over; }
                if (access.Time.GetElapsedTime(start) > BoardSilence.Limit) { return "A board sent no data at the start of the test."; }
                await Task.Delay(Tick);
            }

            return string.Empty;
        }

        string WhyOver() =>
            !shell.IsRecording || LoggingManager.Instance.Session != session ? "The recording stopped: the person stopped it, or the board or the disk ended it."
            : boards.Any(b => !b.IsConnected || !shell.ConnectedDevices.Contains(b)) ? "A board of the test is gone."
            : silence.Find() is { } silent ? $"No data came from {DeviceLabels.For(silent)} for {BoardSilence.Limit.TotalSeconds:0} s."
            : unconfirmed;

        string Drive(int index, double at)
        {
            var step = plan.Steps[index];
            if (!step.Output.CanSwitch) { return $"{step.Output.Name} is no output any more."; }
            var before = step.Output.Device.StreamedLevelSince(step.Output.Pin.Index);
            if (!access.Outputs.Set(step.Output.Pin, step.Level == OutputLevel.High, plan.After[step.Output] == OutputLevel.High, step.Output.Name)) { return $"{step.Output.Name} did not switch: the board is gone."; }
            switched.Add(new SwitchedOutput(step.Output.Id, step.Level, Math.Round(at, 3), IsConfirmed: false));
            changes.Add((before, null));
            ConfirmAsync(switched.Count - 1, step);
            Mark($"{step.Output.Id} {Written(step.Level)}");
            access.Note($"{step.Output.Id} goes to {Written(step.Level)}");
            return string.Empty;
        }

        static string NotConfirmed(string output, OutputLevel level) => $"The board did not confirm that {output} went to {Written(level)}.";

        // The steps go on in the meantime. When something else switches the output before the answer, nobody knows if it had the level.
        async void ConfirmAsync(int index, PlannedStep step)
        {
            var hasLevel = await access.Outputs.HasLevelAsync(step.Output.Pin, step.Level == OutputLevel.High, BoardSilence.Limit);
            if (hasLevel == true)
            {
                switched[index] = switched[index] with { IsConfirmed = true };
                changes[index] = (changes[index].Before, step.Output.Device.StreamedLevelSince(step.Output.Pin.Index));
            }
            else if (unconfirmed.Length == 0) { unconfirmed = NotConfirmed(step.Output.Name, step.Level); }
        }
    }
}
