using System.Collections.ObjectModel;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.ViewModels;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;

namespace Daqifi.Avalonia.Tests.SignalLab;

[Collection(Signals.SignalLabWorker)]
public sealed class AlarmTests : IDisposable
{
    private readonly SignalLabEngine _engine = new();
    private readonly ObservableCollection<LabSignal> _signals = [];
    private readonly AlarmsViewModel _alarms;
    private readonly List<string> _raised = [];
    private long _tick = 1_000_000;

    public AlarmTests()
    {
        var device = new RecordingStreamingDevice();
        for (var i = 0; i < 2; i++)
        {
            _signals.Add(new LabSignal(new AnalogChannel(device, new CoreAnalogChannel(i)) { Name = $"AI{i}" }));
        }

        // The tests take the results themselves, so nothing comes from another thread.
        _alarms = new AlarmsViewModel(_engine, _signals, post: _ => { });
        _alarms.Raised += alarm => _raised.Add(alarm.Title);
    }

    public void Dispose() => _engine.Dispose();

    [Theory]
    [InlineData(AlarmKind.Above, new double[] { 1, 3.1, 2.9, 3.5, 2.4, 3.2 }, 2, true, 3.5)]
    [InlineData(AlarmKind.Below, new double[] { 5, 2.9, 3.1, 2.5, 3.6 }, 1, false, 2.5)]
    [InlineData(AlarmKind.Above, new double[] { 3, 3, 3 }, 0, false, double.NaN)]
    [InlineData(AlarmKind.Above, new double[] { 4, double.NaN, 5 }, 1, true, 5)]
    public void Detector_EndsOnlyWhenTheValueCameBackByTheHysteresis(AlarmKind kind, double[] values, int count, bool isActive, double extreme)
    {
        var detector = new AlarmDetector(kind, 3, 0.5);
        Assert.Equal(count > 0, detector.Feed(values));
        Assert.Equal((count, isActive, extreme), (detector.Count, detector.IsActive, detector.Extreme));
    }

    [Fact]
    public void Detector_WithNoHysteresis_EndsAtTheLevel()
    {
        var detector = new AlarmDetector(AlarmKind.Above, 3, 0);
        Assert.True(detector.Feed([3.1]));
        Assert.False(detector.Feed([3.05]));
        Assert.True(detector.Feed([3]));
        Assert.False(detector.IsActive);
    }

    /// <summary>One sample is enough, however many there are: the alarm looks at each of them.</summary>
    [Fact]
    public void PulseOfOneSample_RaisesTheAlarm_AndTheNoticeStays()
    {
        var alarm = Add(0, "3");
        Send(0, [.. Enumerable.Repeat(1.0, 4000), 3.7, .. Enumerable.Repeat(1.0, 4000)]);
        // A look can come between the pulse and the samples after it.
        Eventually(() => alarm.IsShown && !_alarms.IsAnyActive);
        Assert.Equal("AI0 was above 3.000 V", alarm.Title);
        Assert.StartsWith("Highest 3.700 V", alarm.Detail);
        Assert.Equal([alarm], _alarms.Notices);
        Assert.False(_alarms.IsAnyActive);

        _alarms.DismissCommand.Execute(alarm);
        Assert.False(_alarms.HasNotices);
        Send(0, [3.2, 3.5]);
        Eventually(() => _alarms.IsAnyActive);
        // The highest value is of what came after the user closed the notice.
        Eventually(() => alarm.Detail.StartsWith("Highest 3.500 V", StringComparison.Ordinal));
        Assert.Equal("AI0 is above 3.000 V", alarm.Title);
        Assert.Equal(2, _raised.Count);

        _alarms.EndRun();
        Assert.Equal("AI0 was above 3.000 V", alarm.Title);
        Assert.True(_alarms.HasNotices);
    }

    /// <summary>The worker can get many samples in one look, for example after a pause of the computer.</summary>
    [Fact]
    public void AlarmThatComesAndGoesInOneLook_IsToldWithItsTimes()
    {
        // The engine keeps samples only while it has a task.
        Add(0, "9");
        var (time, told) = (new DateTime(2027, 1, 1, 8, 0, 0), 0);
        var task = new AlarmTask(_signals[0].Key, new AlarmDetector(AlarmKind.Above, 3, 0), () => told++, () => time);
        task.Start(_engine);

        // Up in the first block of samples, and back in the second one.
        Send(0, [.. Enumerable.Range(0, 1300).Select(i => i is > 100 and < 700 ? 4.0 : 1.0)]);
        task.RunOnce(_engine);
        Assert.Equal((1, new AlarmState(false, 1, 4, time, time)), (told, task.State));

        var raisedAt = time = time.AddMinutes(1);
        Send(0, [5]);
        task.RunOnce(_engine);
        Assert.Equal((2, new AlarmState(true, 2, 5, raisedAt, null)), (told, task.State));

        // A higher value is shown some moments later, and it is not a new alarm.
        time = time.AddMinutes(1);
        Send(0, [6]);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            task.RunOnce(_engine);
            return task.State.Extreme == 6;
        }, TimeSpan.FromSeconds(10)));
        Assert.Equal(new AlarmState(true, 2, 6, raisedAt, null), task.State);

        time = time.AddMinutes(1);
        Send(0, [1]);
        task.EndRun();
        Assert.Equal(new AlarmState(false, 2, 6, raisedAt, time), task.State);
        var before = told;
        task.EndRun();
        Assert.Equal(before, told);
    }

    /// <summary>After a disconnect the notice stays, and it said "AI0 was above 3.000".</summary>
    [Fact]
    public void Notice_KeepsItsUnit_WhenTheChannelIsGone()
    {
        var alarm = Add(0, "3");
        Send(0, [1, 3.7, 1]);
        Eventually(() => alarm.IsShown);

        _signals.Clear();
        _alarms.Sync();

        Assert.True(alarm.IsWaiting);
        Assert.Equal("AI0 was above 3.000 V", alarm.Title);
        Assert.StartsWith("Highest 3.700 V", alarm.Detail);
    }

    [Fact]
    public void Editor_RefusesWhatIsNoNumber_AndASecondSaveDoesNotAddItAgain()
    {
        _alarms.BeginAdd(_signals[1]);
        _alarms.EditLevel = "high";
        _alarms.SaveCommand.Execute(null);
        Assert.True(_alarms.HasEditError && _alarms.IsEditorOpen);
        _alarms.EditLevel = "2";
        _alarms.EditHysteresis = "-1";
        _alarms.SaveCommand.Execute(null);
        Assert.True(_alarms.HasEditError);
        _alarms.EditHysteresis = "";
        _alarms.SaveCommand.Execute(null);
        _alarms.SaveCommand.Execute(null);
        Assert.False(_alarms.IsEditorOpen);
        Assert.Equal("Above 2.000 V", Assert.Single(_alarms.Alarms).Limit);

        _alarms.BeginEditCommand.Execute(_alarms.Alarms[0]);
        _alarms.DeleteCommand.Execute(null);
        Assert.Equal((1, true, "Delete it?"), (_alarms.Alarms.Count, _alarms.IsEditorOpen, _alarms.DeleteText));
        _alarms.BeginEditCommand.Execute(_alarms.Alarms[0]);
        Assert.Equal("Delete", _alarms.DeleteText);
        _alarms.DeleteCommand.Execute(null);
        _alarms.DeleteCommand.Execute(null);
        Assert.Empty(_alarms.Alarms);
        Assert.False(_engine.IsCollecting);
    }

    /// <summary>The stream stops at once after the pulse, before the worker thread looked at it.</summary>
    [Fact]
    public void Alarm_InTheLastSamples_IsOverWhenTheStreamStopped()
    {
        for (var i = 0; i < 50; i++)
        {
            var alarm = Add(0, "3");
            Send(0, [1, 4]);
            _alarms.EndRun();
            Assert.True(alarm.IsPast);
            Assert.Equal("AI0 was above 3.000 V", alarm.Title);
            Thread.Sleep(i % 5);
            _alarms.Refresh();
            Assert.True(alarm.IsPast);
            _alarms.BeginEditCommand.Execute(alarm);
            _alarms.DeleteCommand.Execute(null);
            _alarms.DeleteCommand.Execute(null);
        }
    }

    [Fact]
    public void Edit_WhileTheChannelIsOff_KeepsTheChannel_AndTheSwitch()
    {
        var alarm = Add(1, "3");
        _alarms.ToggleCommand.Execute(alarm);
        _signals.RemoveAt(1);
        _alarms.Sync();

        _alarms.BeginEditCommand.Execute(alarm);
        Assert.Null(_alarms.EditSignal);
        _alarms.EditLevel = "4";
        _alarms.SaveCommand.Execute(null);
        Assert.Equal(("AI1", 4.0, false), (alarm.Definition.Signal.Name, alarm.Definition.Level, alarm.IsOn));
    }

    /// <summary>An alarm that is off, or whose channel is off, costs nothing.</summary>
    [Fact]
    public void Alarm_WorksOnlyWhileItAndItsChannelAreOn()
    {
        var alarm = Add(0, "3");
        Assert.True(_engine.IsCollecting);
        _alarms.ToggleCommand.Execute(alarm);
        Assert.False(_engine.IsCollecting);
        _alarms.ToggleCommand.Execute(alarm);
        Assert.True(_engine.IsCollecting);

        var signal = _signals[0];
        _signals.RemoveAt(0);
        _alarms.Sync();
        Assert.False(_engine.IsCollecting);
        Assert.True(alarm.IsWaiting);
        Assert.Equal("AI0", alarm.Name);
        _signals.Insert(0, signal);
        _alarms.Sync();
        Assert.True(_engine.IsCollecting);
    }

    /// <summary>The count goes on when the channel goes off and on: the notice must come for the next time too.</summary>
    [Fact]
    public void Alarm_ThatStartsAgain_StillTellsTheNextTime()
    {
        var alarm = Add(0, "3");
        Send(0, [1, 4, 1, 4, 1, 4, 1]);
        Eventually(() => alarm.State.Count == 3);
        _alarms.DismissCommand.Execute(alarm);
        var signal = _signals[0];
        _signals.RemoveAt(0);
        _alarms.Sync();
        _signals.Insert(0, signal);
        _alarms.Sync();
        Assert.False(alarm.IsShown);
        Send(0, [1, 4]);
        Eventually(() => alarm.IsShown);
        Assert.Equal(4, alarm.State.Count);
        Assert.Equal([alarm], _alarms.Notices);
    }

    /// <summary>A late sample of a device that left the stream raises nothing, and the next stream has the alarm again.</summary>
    [Fact]
    public void Alarm_OfADeviceThatLeft_IsOverUntilTheNextRun()
    {
        var alarm = Add(0, "3");
        Send(0, [4]);
        Eventually(() => alarm.IsActive);
        _alarms.EndRunOf("another device");
        Assert.True(alarm.IsActive);

        _alarms.EndRunOf(_signals[0].Key.DeviceSerial);
        Assert.False(alarm.IsActive);
        Send(0, [5]);
        _alarms.EndRun();
        Assert.Equal(1, alarm.State.Count);

        _engine.StartRun();
        _alarms.StartRun();
        Send(0, [6]);
        Eventually(() => alarm.IsActive);
        Assert.Equal(2, alarm.State.Count);
    }

    /// <summary>"102 times" was of four runs. The old notice stays until the new run raises the alarm.</summary>
    [Fact]
    public void Notice_CountsFromZeroWithEachRun()
    {
        var alarm = Add(0, "3");
        Send(0, [1, 9, 1, 4, 1, 4, 1]);
        Eventually(() => alarm.State.Count == 3);
        _alarms.EndRun();

        _engine.StartRun();
        _alarms.StartRun();
        Assert.True(alarm.IsShown);
        Assert.StartsWith("Highest 9.000 V", alarm.Detail);
        Assert.EndsWith("3 times", alarm.Detail);

        Send(0, [1, 4, 1]);
        Eventually(() => alarm.State.Count == 4 && !alarm.IsActive);
        Assert.StartsWith("Highest 4.000 V", alarm.Detail);
        Assert.DoesNotContain("times", alarm.Detail);
        Send(0, [4, 1]);
        Eventually(() => alarm.Detail.EndsWith("2 times", StringComparison.Ordinal));
    }

    [Fact]
    public void Alarms_AreKeptInTheSettings()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var store = new SignalLabSettingsStore(Path.Combine(folder, "lab.json"));
            var definition = new AlarmDefinition(new SignalKey("SN1", "AI3"), "Motor", AlarmKind.Below, -1.5, 0.25, IsOn: false);
            store.Save(new SignalLabSettings { Alarms = [definition] });
            Assert.Equal([definition], store.Load().Alarms);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A signal with noise at its limit must not fill the log, and must not change the bell at each picture.</summary>
    [Fact]
    public void AlarmThatComesAgainAndAgain_IsOneNoticeInTheBell_AndOneLineInTheLog()
    {
        var center = new NotificationCenter();
        var log = new List<string>();
        AlarmsInBell.Show(_alarms, center.NewSlot, log.Add);
        var changes = 0;
        center.Notices.CollectionChanged += (_, _) => changes++;
        var alarm = Add(0, "3");
        var from = DateTime.Now;
        for (var i = 1; i <= 40; i++)
        {
            Send(0, [1, 4]);
            Eventually(() => alarm.State.Count == i);
        }

        Assert.Equal(40, _raised.Count);
        Assert.Equal(["Alarm: Above 3.000 V."], log);
        Assert.Contains("AI0 went above 3.000 V", Assert.Single(center.Notices).Message);
        // One for each second of the clock at most.
        Assert.InRange(changes, 1, (int)(DateTime.Now - from).TotalSeconds + 2);

        center.Notices[0].Dismiss!.Execute(null);
        Assert.Empty(center.Notices);
        Assert.False(_alarms.HasNotices);
        Send(0, [1, 4]);
        Eventually(() => alarm.State.Count == 41);
        Assert.Single(center.Notices);
        Assert.Equal(2, log.Count);
    }

    /// <summary>The phone has a list of its own, the newest first, and a new Android activity gives it a new view model.</summary>
    [Fact]
    public void BellOfThePhone_HasTheNewestAlarmFirst_AndLetsGoOfAnOldViewModel()
    {
        ObservableCollection<Daqifi.Desktop.Models.Notifications> notices = [new() { Message = "Another notice" }];
        var stop = AlarmsInBell.Show(_alarms, () => new NotificationCenter.Slot(notices, isNewestFirst: true), _ => { });
        var alarm = Add(0, "3");
        Send(0, [1, 4]);
        Eventually(() => alarm.State.Count == 1);
        Assert.Contains("AI0 went above 3.000 V", notices[0].Message);
        Assert.Equal(2, notices.Count);

        stop();
        Assert.Equal("Another notice", Assert.Single(notices).Message);
        Send(0, [1, 4]);
        Eventually(() => alarm.State.Count == 2);
        Assert.Single(notices);
    }

    /// <summary>A screen reader has only the name of the row, and a dim icon says nothing to it.</summary>
    [Fact]
    public void Row_SaysWhyItLooksAtNothing()
    {
        var alarm = Add(0, "3");
        Assert.Equal(("Above 3.000 V", "Alarm: AI0 above 3.000 V, on"), (alarm.Row, alarm.RowName));

        _alarms.ToggleCommand.Execute(alarm);
        Assert.Equal(("Above 3.000 V  ·  off", "Alarm: AI0 above 3.000 V, off"), (alarm.Row, alarm.RowName));
        _alarms.ToggleCommand.Execute(alarm);

        alarm.Task!.HasFailed = true;
        _alarms.CheckTasks();
        Assert.EndsWith("stopped by an error", alarm.Row);
        _alarms.ToggleCommand.Execute(alarm);
        _alarms.ToggleCommand.Execute(alarm);
        _alarms.CheckTasks();
        Assert.Equal("Above 3.000 V", alarm.Row);

        _signals.RemoveAt(0);
        _alarms.Sync();
        Assert.EndsWith("channel off", alarm.RowName);
    }

    private AlarmViewModel Add(int signal, string level)
    {
        _alarms.BeginAdd(_signals[signal]);
        _alarms.EditLevel = level;
        _alarms.EditHysteresis = "0.1";
        _alarms.SaveCommand.Execute(null);
        return _alarms.Alarms[^1];
    }

    private void Send(int signal, double[] values)
    {
        foreach (var value in values)
        {
            _engine.Log(new DataSample
            {
                DeviceSerialNo = _signals[signal].Key.DeviceSerial, ChannelName = _signals[signal].Key.Name, Value = value, TimestampTicks = _tick += 10_000,
            });
        }
    }

    private void Eventually(Func<bool> condition) => Assert.True(SpinWait.SpinUntil(() =>
    {
        _alarms.Refresh();
        return condition();
    }, TimeSpan.FromSeconds(10)), "The alarms did not get there in 10 s.");
}
