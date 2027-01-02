using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Channel;
using Daqifi.SignalLab;
using Xunit;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;

namespace Daqifi.Avalonia.Tests.SignalLab;

[Collection(Signals.SignalLabWorker)]
public sealed class AlarmSignalsTests : IDisposable
{
    private readonly FakeSignaler _signaler = new();
    private readonly string _folder = Directory.CreateTempSubdirectory().FullName;
    private long _now = 1000;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Nothing_IsOn_ByDefault()
    {
        var signals = New(isSoundOn: false, isNotificationOn: false);
        signals.Raise("a", "", "");
        Assert.Empty(_signaler.Calls);
        Assert.False(new SignalLabSettings().AlarmSound || new SignalLabSettings().AlarmNotification);
    }

    [Fact]
    public void AlarmsAtTheSameMoment_MakeOneSound()
    {
        var signals = New(isSoundOn: true, isNotificationOn: false);
        foreach (var alarm in new[] { "a", "b", "c" }) { signals.Raise(alarm, "", ""); }
        Assert.Equal(["sound"], _signaler.Calls);
    }

    /// <summary>50 times in a second, for a minute.</summary>
    [Fact]
    public void AlarmThatFlaps_MakesOneSoundInFiveSeconds_AndOneNotification()
    {
        _signaler.IsAppInFront = false;
        var signals = New(isSoundOn: true, isNotificationOn: true);
        for (var end = _now + 60_000; _now < end; _now += 20) { signals.Raise("a", "", ""); }
        Assert.Equal(["notify 1 with sound", .. Enumerable.Repeat("sound", 11)], _signaler.Calls);
    }

    [Fact]
    public void Notification_ComesOnlyWhenTheAppIsNotInFront_ButTheSoundAlways()
    {
        var signals = New(isSoundOn: true, isNotificationOn: true);
        signals.Raise("a", "", "");
        Assert.Equal(["sound"], _signaler.Calls);
        _signaler.IsAppInFront = false;
        _now += 1000;
        signals.Raise("a", "", "");
        Assert.Equal(["sound", "notify 1"], _signaler.Calls);
    }

    [Fact]
    public void Notification_ComesAgain_AfterTheUserClosedTheNotice()
    {
        _signaler.IsAppInFront = false;
        var signals = New(isSoundOn: false, isNotificationOn: true);
        signals.Raise("a", "", "");
        signals.Raise("a", "", "");
        signals.Raise("b", "", "");
        signals.Close("a");
        signals.Close("a");
        signals.Raise("a", "", "");
        signals.CloseAll();
        Assert.Equal(["notify 1", "notify 2", "withdraw 1", "notify 3"], _signaler.Calls[..4]);
        Assert.Equal(["withdraw 2", "withdraw 3"], _signaler.Calls[4..].Order());
    }

    [Fact]
    public void Settings_ThatComeFromAnotherComputer_DoNothingThatThisOneCannot()
    {
        (_signaler.CanPlaySound, _signaler.CanNotify, _signaler.IsAppInFront) = (false, false, false);
        New(isSoundOn: true, isNotificationOn: true).Raise("a", "", "");
        Assert.Empty(_signaler.Calls);
    }

    [Fact]
    public void OldSettingsFile_WithoutTheFields_IsOff()
    {
        File.WriteAllText(SettingsPath, """{ "IsOpen": true, "Alarms": [] }""");
        var settings = new SignalLabSettingsStore(SettingsPath).Load();
        Assert.Equal((true, false, false), (settings.IsOpen, settings.AlarmSound, settings.AlarmNotification));
    }

    [Fact]
    public void Switches_AreKept_AndTheSoundPlaysOnceWhenItGoesOn()
    {
        using var engine = new SignalLabEngine();
        var signaling = Open(engine);
        Assert.Equal((false, false), (signaling.IsSoundOn, signaling.IsNotificationOn));
        signaling.ToggleSoundCommand.Execute(null);
        signaling.ToggleNotificationCommand.Execute(null);
        Assert.Equal(["sound", "ask"], _signaler.Calls);

        _signaler.Calls.Clear();
        var next = Open(engine);
        Assert.Equal((true, true), (next.IsSoundOn, next.IsNotificationOn));
        Assert.DoesNotContain("sound", _signaler.Calls);
        next.ToggleSoundCommand.Execute(null);
        Assert.DoesNotContain("sound", _signaler.Calls);
        Assert.Equal((false, true), (Open(engine).IsSoundOn, Open(engine).IsNotificationOn));
    }

    /// <summary>Android answers at once. A permission that the user gives later must not turn the switch on again.</summary>
    [Fact]
    public void PermissionThatIsGoneAtTheStart_TurnsTheSwitchOffForGood()
    {
        using var engine = new SignalLabEngine();
        Open(engine).ToggleNotificationCommand.Execute(null);
        Open(engine).ToggleSoundCommand.Execute(null);
        _signaler.Answer = Task.FromResult(false);
        var refused = Open(engine);
        Assert.Equal((true, false, "Allow it."), (refused.IsSoundOn, refused.IsNotificationOn, refused.Problem));
        _signaler.Answer = Task.FromResult(true);
        var next = Open(engine);
        Assert.Equal((true, false, ""), (next.IsSoundOn, next.IsNotificationOn, next.Problem));
    }

    [Fact]
    public async Task RefusedNotification_GoesOffAgain_AndSaysWhy()
    {
        using var engine = new SignalLabEngine();
        var signaling = Open(engine);
        var answer = new TaskCompletionSource<bool>();
        _signaler.Answer = answer.Task;
        signaling.ToggleNotificationCommand.Execute(null);
        Assert.True(signaling.IsNotificationOn);
        answer.SetResult(false);
        await signaling.Asking;
        Assert.Equal((false, "Allow it."), (signaling.IsNotificationOn, signaling.Problem));
        Assert.False(new SignalLabSettingsStore(SettingsPath).Load().AlarmNotification);

        _signaler.Answer = Task.FromResult(true);
        signaling.ToggleNotificationCommand.Execute(null);
        await signaling.Asking;
        Assert.True(signaling.IsNotificationOn);
        Assert.False(signaling.HasProblem);
    }

    /// <summary>The way back from "Don't allow" (#1907): the button is there only with the text, and where the app can open the page.</summary>
    [Fact]
    public async Task RefusedNotification_HasAButtonToTheSettings_WhereTheAppCanOpenThem()
    {
        var signaling = new AlarmSignalsViewModel(_signaler);
        _signaler.OpenSettings = () => _signaler.Calls.Add("settings");
        Assert.False(signaling.CanOpenSettings);

        _signaler.Answer = Task.FromResult(false);
        signaling.ToggleNotificationCommand.Execute(null);
        await signaling.Asking;
        Assert.True(signaling.CanOpenSettings);
        signaling.OpenSettingsCommand.Execute(null);
        Assert.Equal(["ask", "settings"], _signaler.Calls);

        _signaler.OpenSettings = () => throw new InvalidOperationException("no activity");
        signaling.OpenSettingsCommand.Execute(null);
        Assert.Equal("Allow it.", signaling.Problem);

        _signaler.OpenSettings = null;
        Assert.False(signaling.CanOpenSettings);
    }

    [Fact]
    public async Task Answer_ThatComesAfterTheUserTurnedItOff_SaysNothing()
    {
        var signaling = new AlarmSignalsViewModel(_signaler);
        var answer = new TaskCompletionSource<bool>();
        _signaler.Answer = answer.Task;
        signaling.ToggleNotificationCommand.Execute(null);
        signaling.ToggleNotificationCommand.Execute(null);
        answer.SetException(new InvalidOperationException());
        await signaling.Asking;
        Assert.False(signaling.IsNotificationOn);
        Assert.False(signaling.HasProblem);
    }

    [Fact]
    public async Task PermissionThatIsGoneAtTheStart_TurnsTheNotificationOff()
    {
        _signaler.Answer = Task.FromResult(false);
        var signaling = new AlarmSignalsViewModel(_signaler);
        signaling.Load(isSoundOn: false, isNotificationOn: true);
        await signaling.Asking;
        Assert.False(signaling.IsNotificationOn);
        Assert.True(signaling.HasProblem);
    }

    /// <summary>From the samples to the signaler, also when that one fails.</summary>
    [Fact]
    public void RaisedAlarm_Signals_AndAnAlarmThatTheUserTurnsOffOrDeletesDoesNot()
    {
        using var engine = new SignalLabEngine();
        var signal = new LabSignal(new AnalogChannel(new RecordingStreamingDevice(), new CoreAnalogChannel(0)) { Name = "-AI0" });
        var signaling = new AlarmSignalsViewModel(_signaler, () => _now += AlarmSignals.SoundIntervalMs);
        signaling.Load(isSoundOn: true, isNotificationOn: false);
        var alarms = new AlarmsViewModel(engine, new ObservableCollection<LabSignal> { signal }, post: _ => { }, signaling);
        alarms.BeginAdd(signal);
        alarms.EditLevel = "3";
        alarms.SaveCommand.Execute(null);
        var tick = 1_000_000L;

        Send(1, 4, 1);
        alarms.EndRun();
        Assert.Equal(["sound"], _signaler.Calls);

        // The last samples raise it, and nobody has seen that when the user turns it off.
        Send(4);
        alarms.ToggleCommand.Execute(alarms.Alarms[0]);
        Assert.False(alarms.HasNotices);
        Assert.Equal(["sound"], _signaler.Calls);

        alarms.ToggleCommand.Execute(alarms.Alarms[0]);
        _signaler.IsAppInFront = false;
        signaling.ToggleNotificationCommand.Execute(null);
        _signaler.Error = new InvalidOperationException();
        Send(1, 4, 1);
        alarms.EndRun();
        Assert.True(alarms.HasNotices);
        Assert.Equal("-AI0 went above 3.000 V", _signaler.Title);

        _signaler.Calls.Clear();
        Send(4);
        alarms.BeginEditCommand.Execute(alarms.Alarms[0]);
        alarms.DeleteCommand.Execute(null);
        alarms.DeleteCommand.Execute(null);
        Assert.Equal(["withdraw 1"], _signaler.Calls);

        void Send(params double[] values)
        {
            foreach (var value in values)
            {
                engine.Log(new DataSample { DeviceSerialNo = signal.Key.DeviceSerial, ChannelName = signal.Key.Name, Value = value, TimestampTicks = tick += 10_000 });
            }
        }
    }

    [Fact]
    public void Linux_GivesTheTextAsArguments_AndCannotDoWhatItDoesNotFind()
    {
        var started = new BlockingQueue();
        var linux = new LinuxAlarmSignaler(program => $"/usr/bin/{program}", _ => true, started.Add);
        Assert.True(linux.CanPlaySound && linux.CanNotify);
        linux.Notify(1, "--help; $(reboot) \"<b>", "At 10:00", withSound: true);
        Assert.Equal(["/usr/bin/paplay", "/usr/share/sounds/freedesktop/stereo/dialog-warning.oga"], started.Take());
        Assert.Equal(["/usr/bin/notify-send", "--app-name=DAQiFi", "--icon=dialog-warning", "--", "--help; $(reboot) \"<b>", "At 10:00"], started.Take());

        var onlyCanberra = new LinuxAlarmSignaler(program => program == "canberra-gtk-play" ? program : null, _ => true, started.Add);
        Assert.False(onlyCanberra.CanNotify);
        onlyCanberra.PlaySound();
        Assert.Equal(["canberra-gtk-play", "--id=dialog-warning"], started.Take());

        var none = new LinuxAlarmSignaler(_ => null, _ => true, started.Add);
        Assert.False(none.CanPlaySound || none.CanNotify);
    }

    /// <summary>No sound is played: the test takes the command line in the place of the player.</summary>
    [Fact]
    public void Mac_PlaysASoundOfTheSystem_AndHasNoNotificationOutsideOfAnApp()
    {
        if (!OperatingSystem.IsMacOS()) { return; }
        var started = new BlockingQueue();
        var mac = new MacAlarmSignaler(started.Add);
        Assert.True(mac.CanPlaySound);
        mac.PlaySound();
        Assert.Equal([MacAlarmSignaler.Player, MacAlarmSignaler.SoundFile], started.Take());
        // The tests run in the dotnet host. The notification center would end the process.
        Assert.False(mac.CanNotify);
        mac.Notify(1, "a", "b", withSound: false);
        mac.Withdraw(1);
        mac.PlaySound();
        started.Take();
    }

    /// <summary>The size that shellapi.h gives. Windows refuses another one.</summary>
    [Fact]
    public void Windows_DataOfTheIcon_HasTheSizeOfWindows()
    {
        Assert.Equal(976, Marshal.SizeOf<WindowsAlarmSignaler.NotifyIconData>());
        Assert.Equal((nint)820, Marshal.OffsetOf<WindowsAlarmSignaler.NotifyIconData>(nameof(WindowsAlarmSignaler.NotifyIconData.szInfoTitle)));
    }

    [Fact]
    public void Windows_ALongTitle_IsCutBetweenCharacters()
    {
        Assert.Equal("AI7", WindowsAlarmSignaler.Cut("AI7", 8));
        Assert.Equal("1234567", WindowsAlarmSignaler.Cut("1234567", 8));
        Assert.Equal("123456…", WindowsAlarmSignaler.Cut("12345678", 8));
        // The sixth place has the first half of the emoji.
        Assert.Equal("12345…", WindowsAlarmSignaler.Cut("12345\U0001F6008", 8));
    }

    private string SettingsPath => Path.Combine(_folder, "lab.json");

    private AlarmSignals New(bool isSoundOn, bool isNotificationOn) =>
        new(_signaler, () => _now) { IsSoundOn = isSoundOn, IsNotificationOn = isNotificationOn };

    private AlarmSignalsViewModel Open(SignalLabEngine engine) =>
        new SignalLabViewModel(engine, store: new SignalLabSettingsStore(SettingsPath), signaler: _signaler).Alarms.Signaling;

    private sealed class BlockingQueue
    {
        private readonly System.Collections.Concurrent.BlockingCollection<string[]> _started = [];

        public void Add(ProcessStartInfo program)
        {
            Assert.False(program.UseShellExecute);
            _started.Add([program.FileName, .. program.ArgumentList]);
        }

        public string[] Take() => _started.TryTake(out var program, TimeSpan.FromSeconds(10)) ? program : throw new TimeoutException();
    }

    private sealed class FakeSignaler : IAlarmSignaler
    {
        public List<string> Calls { get; } = [];
        public bool CanPlaySound { get; set; } = true;
        public bool CanNotify { get; set; } = true;
        public bool IsAppInFront { get; set; } = true;
        public string NotificationHint => "";
        public string RefusedText => "Allow it.";
        public Action? OpenSettings { get; set; }
        public Task<bool> Answer { get; set; } = Task.FromResult(true);
        public Exception? Error { get; set; }
        public string Title { get; private set; } = "";

        public void PlaySound() => Calls.Add("sound");

        public Task<bool> AskToNotifyAsync()
        {
            Calls.Add("ask");
            return Answer;
        }

        public void Notify(int id, string title, string text, bool withSound)
        {
            Title = title;
            Calls.Add($"notify {id}{(withSound ? " with sound" : "")}");
            if (Error is not null) { throw Error; }
        }

        public void Withdraw(int id) => Calls.Add($"withdraw {id}");
    }
}
