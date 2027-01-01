using System.Collections.ObjectModel;
using System.Net;
using System.Net.Sockets;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views;
using Daqifi.Demo;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>An alarm that switches an output. The rules themselves are tested in Core (OutputRuleSet).</summary>
[Collection(Signals.SignalLabWorker)]
public sealed class AlarmOutputTests : IDisposable
{
    private readonly SignalLabEngine _engine = new();
    private readonly ObservableCollection<LabSignal> _signals = [];
    private readonly LinkedDevice _device = new() { DeviceSerialNo = "SN-RULE" };
    private readonly DigitalChannel _pin;
    private readonly AlarmsViewModel _alarms;
    private readonly List<string> _leftOn = [];
    private long _tick = 1_000_000;
    private bool _isConnected = true;

    /// <summary>The same board after its cable came back, which is a new device for the app.</summary>
    private LinkedDevice? _again;

    /// <summary>A device whose link the test can cut: it then still takes each command, as a dead link does.</summary>
    private sealed class LinkedDevice() : CoreBackedBenchDevice(analogInputs: 2, digitalChannels: 4), IStreamingDevice
    {
        private bool _isSilent;
        private long _frames;

        public void Cut() => _isSilent = true;

        public void SendFrame() => (_isSilent, _frames) = (false, _frames + 1);

        public override bool IsStreamSilent => _isSilent;

        long IStreamingDevice.ReceivedStreamFrameCount => _frames;

        /// <summary>What the board says when the app asks it for a level. Null is no answer.</summary>
        public Func<DigitalChannel, bool?> Answer { get; set; } = pin => pin.IsDigitalOn;

        public int Questions { get; private set; }

        public override Task<bool?> AskForLevelAsync(DigitalChannel pin)
        {
            Questions++;
            return Task.FromResult(Answer(pin));
        }
    }

    /// <summary>The commands of the setup.</summary>
    private int _sentBefore;

    public AlarmOutputTests() : this(TimeSpan.FromMinutes(1))
    {
    }

    /// <param name="silence">Long, so that a slow computer does not make an alarm blind in the middle of a test.</param>
    /// <param name="post">Gets what the worker thread gives to the UI thread. The tests without it take the results themselves.</param>
    private AlarmOutputTests(TimeSpan silence, Action<Action>? post = null)
    {
        for (var i = 0; i < 2; i++) { _signals.Add(new LabSignal(_device.AddAnalogInput(i, $"AI{i}"))); }
        _device.AddDigitalChannel(2, "DIO2");
        _pin = _device.AddDigitalChannel(3, "DIO3");
        _pin.IsOutput = true;
        _alarms = new AlarmsViewModel(_engine, _signals, post: post ?? (_ => { }), silence: silence);
        _alarms.Outputs.Pins = () => _isConnected ? (_again ?? _device).DataChannels : [];
        _alarms.Outputs.LeftOn += _leftOn.Add;
        _sentBefore = _device.Sent.Count;
    }

    public void Dispose()
    {
        _engine.Dispose();
        _again?.Dispose();
        _device.Dispose();
    }

    [Fact]
    public void Alarm_SwitchesTheOutput_AndBack()
    {
        var alarm = Add();
        Start();
        Send(0, 1);
        Eventually("0");
        Send(0, 4);
        Eventually("0", "1");
        Assert.True(_pin.IsDigitalOn);
        Assert.Equal("Above 3.000 V  ·  DIO3 HIGH", alarm.Row);

        Send(0, 1);
        Eventually("0", "1", "0");
        Assert.False(_pin.IsDigitalOn);
    }

    [Fact]
    public void AlarmBelowALimit_SwitchesTheOutputWhenTheValueIsTooLow()
    {
        Add(kind: AlarmKind.Below);
        Start();
        Send(0, 4);
        Eventually("0");
        Send(0, 1);
        Eventually("0", "1");
        Send(0, 4);
        Eventually("0", "1", "0");
    }

    /// <summary>The other tests take the level themselves. In the app the worker asks the UI thread to do it.</summary>
    [Fact]
    public void Level_ComesToTheOutputWithoutAQuestionForIt()
    {
        var posted = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        using var test = new AlarmOutputTests(TimeSpan.FromMinutes(1), posted.Enqueue);
        test.Add();
        test.Start();
        test.Send(0, 4);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            while (posted.TryDequeue(out var action)) { action(); }
            return test.Levels().Count > 0;
        }, TimeSpan.FromSeconds(10)));
        Assert.Equal(["1"], test.Levels());
    }

    /// <summary>A pulse is long over when the user adds an alarm that keeps its output on.</summary>
    [Fact]
    public void SamplesFromBeforeTheAlarm_DoNotSwitchItsOutput()
    {
        // This one makes the engine keep the samples.
        _alarms.BeginAdd(_signals[0]);
        _alarms.EditLevel = "3";
        _alarms.SaveCommand.Execute(null);
        var first = _alarms.Alarms[0];
        Start();
        Send(0, 1, 4, 1);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            _alarms.Refresh();
            return first.State.Count == 1;
        }, TimeSpan.FromSeconds(10)));

        Add(switchesBack: false);
        Send(0, 1);
        var task = (OutputRuleTask)_alarms.Outputs.TaskOf(AlarmOutputs.KeyOf(_pin))!;
        task.RunOnce(_engine);
        _alarms.Outputs.Refresh();
        Assert.DoesNotContain("1", Levels());
        Send(0, 4);
        task.RunOnce(_engine);
        _alarms.Outputs.Refresh();
        Assert.Equal("1", Levels()[^1]);
    }

    /// <summary>One sample is enough, at each place in a part of the stream that the worker looks at in one go.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(510)]
    [InlineData(511)]
    [InlineData(512)]
    [InlineData(513)]
    [InlineData(1023)]
    [InlineData(1299)]
    public void PulseOfOneSample_SwitchesTheOutput(int at)
    {
        _alarms.BeginAdd(_signals[0]);
        _alarms.EditLevel = "9";
        _alarms.SaveCommand.Execute(null);
        // Not added to the engine, so its worker does not run it in the middle of the samples.
        var task = new OutputRuleTask(
            [(_signals[0].Key, new Daqifi.Core.Automation.OutputRule(Daqifi.Core.Automation.LimitSide.Above, 3, 0, true, false, false))],
            TimeSpan.FromMinutes(1), () => { });
        _engine.StartRun();
        task.Begin(_engine);
        Send(0, [.. Enumerable.Range(0, 1300).Select(i => i == at ? 4.0 : 1.0)]);
        task.RunOnce(_engine);
        Assert.True(task.TakeLevel());
    }

    [Theory]
    [InlineData(OutputAtStop.Low, "0")]
    [InlineData(OutputAtStop.High, "1")]
    [InlineData(OutputAtStop.Keep, null)]
    public void StreamStops_TheOutputGetsItsLevelForThat_AndNothingComesAfterIt(OutputAtStop atStop, string? level)
    {
        Add(atStop: atStop);
        Start();
        Send(0, 4);
        Eventually("1");

        // The last samples can be past the limit too, and the worker can be in the middle of them.
        Send(0, 1, 4, 1, 4);
        _alarms.EndRun();
        var atEnd = Levels();
        Assert.Equal(level ?? atEnd[^1], atEnd[^1]);
        Send(0, 4, 4, 4);
        Assert.True(SpinWait.SpinUntil(() => _engine.IsAsleep, TimeSpan.FromSeconds(10)));
        _alarms.Refresh();
        _alarms.Outputs.Refresh();
        Assert.Equal(atEnd, Levels());
    }

    /// <summary>A WiFi link can go silent and stay connected. No sample wakes the worker then.</summary>
    [Fact]
    public void SilentStream_SwitchesTheOutputOff_AndTheNextSampleStartsAgain()
    {
        using var test = new AlarmOutputTests(TimeSpan.FromSeconds(1.5));
        test.Add();
        test.Start();
        test.Send(0, 4);
        test.Eventually("1");
        test.Eventually("1", "0");
        // The link was dead for longer than the shortest time between two switches.
        Thread.Sleep(600);
        // The board can get the LOW only now, so the HIGH must not follow at once.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        test.Send(0, 4);
        test.Eventually("1", "0", "1");
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(490), $"HIGH came after {clock.Elapsed}.");
    }

    [Fact]
    public void WithoutAStream_NothingIsSent()
    {
        var alarm = Add();
        _alarms.ToggleCommand.Execute(alarm);
        _alarms.EndRun();
        Assert.Empty(Levels());
    }

    /// <summary>The user turns the alarm off, changes it, deletes it, or turns its channel off: nobody looks after the output.</summary>
    [Theory]
    [InlineData("off")]
    [InlineData("delete")]
    [InlineData("channel")]
    [InlineData("no output")]
    [InlineData("suspend")]
    [InlineData("disconnect")]
    [InlineData("error")]
    public void AlarmThatStopsLooking_LetsTheOutputGo(string how)
    {
        var alarm = Add();
        Start();
        Send(0, 4);
        Eventually("1");
        switch (how)
        {
            case "off": _alarms.ToggleCommand.Execute(alarm); break;
            case "delete":
                _alarms.BeginEditCommand.Execute(alarm);
                _alarms.DeleteCommand.Execute(null);
                _alarms.DeleteCommand.Execute(null);
                break;
            case "channel":
                _signals.RemoveAt(0);
                _alarms.Sync();
                break;
            case "no output":
                _alarms.BeginEditCommand.Execute(alarm);
                _alarms.EditOutput = _alarms.EditOutputs[0];
                _alarms.SaveCommand.Execute(null);
                break;
            case "suspend": _alarms.Outputs.Suspend(); break;
            case "disconnect": _alarms.Outputs.Release("SN-RULE"); break;
            case "error":
                _alarms.Outputs.TaskOf(AlarmOutputs.KeyOf(_pin))!.HasFailed = true;
                _alarms.CheckTasks();
                Assert.EndsWith("DIO3 stopped by an error", alarm.Row);
                break;
        }

        Assert.Equal(["1", "0"], Levels());
    }

    /// <summary>The user changes an alarm after the stop. No sample comes, and that is no silence.</summary>
    [Fact]
    public void AlarmThatIsAddedAfterTheStop_LeavesTheOutputAlone()
    {
        using var test = new AlarmOutputTests(TimeSpan.FromMilliseconds(200));
        test.Start();
        test._alarms.EndRun();
        test.Add(atStop: OutputAtStop.High);
        Assert.False(SpinWait.SpinUntil(() =>
        {
            test._alarms.Outputs.Refresh();
            return test.Levels().Count > 0;
        }, TimeSpan.FromSeconds(2)), "The output was switched without a stream.");
    }

    [Fact]
    public void AlarmThatIsAddedAfterASuspend_WorksAtOnce()
    {
        Start();
        _alarms.Outputs.Suspend();
        _alarms.Outputs.Resume();
        Add();
        Send(0, 4);
        Eventually("1");
    }

    [Fact]
    public void AfterASuspend_TheAlarmLooksAgain()
    {
        Add();
        Start();
        _alarms.Outputs.Suspend();
        Send(0, 4);
        Thread.Sleep(100);
        _alarms.Outputs.Refresh();
        Assert.Equal(["0"], Levels());

        _alarms.Outputs.Resume();
        Send(0, 4);
        Eventually("0", "1");
    }

    /// <summary>A second alarm that the user adds or changes must not make the output of the first one fall and rise.</summary>
    [Fact]
    public void ChangeOfAnotherAlarm_DoesNotTouchTheOutput()
    {
        Add();
        Start();
        Send(0, 4);
        Eventually("1");
        _alarms.BeginAdd(_signals[1]);
        _alarms.EditLevel = "2";
        _alarms.SaveCommand.Execute(null);
        Assert.Equal(["1"], Levels());
    }

    [Fact]
    public void AlarmThatIsAddedDuringTheStream_WorksAtOnce()
    {
        Start();
        Add();
        Send(0, 4);
        Eventually("1");
    }

    /// <summary>What is wired to a pin that the user did not set to output can break.</summary>
    [Fact]
    public void Input_IsNeverMadeAnOutput_AndTheRowSaysWhy()
    {
        var alarm = Add();
        _pin.IsOutput = false;
        _sentBefore = _device.Sent.Count;
        Start();
        Send(0, 4);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            _alarms.Outputs.Refresh();
            return alarm.HasOutputProblem;
        }, TimeSpan.FromSeconds(10)));
        Assert.Equal("Above 3.000 V  ·  DIO3 is an input", alarm.Row);
        Assert.DoesNotContain(_device.Sent.Skip(_sentBefore), c => c.StartsWith("DIO:PORT", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The pin gives pulses for something that the user set up. A level would end them.</summary>
    [Fact]
    public void OutputWithPwm_IsLeftAlone_AndTheRowSaysWhy()
    {
        var alarm = Add();
        _pin.IsPwmEnabled = true;
        Assert.True(_pin.IsPwmEnabled);
        _sentBefore = _device.Sent.Count;
        Start();
        Send(0, 4);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            _alarms.Outputs.Refresh();
            return alarm.HasOutputProblem;
        }, TimeSpan.FromSeconds(10)));
        Assert.Equal("Above 3.000 V  ·  DIO3 PWM is on", alarm.Row);
        Assert.Empty(Levels());

        // The next start tries again.
        _alarms.EndRun();
        _pin.IsPwmEnabled = false;
        _sentBefore = _device.Sent.Count;
        Start();
        Assert.False(alarm.HasOutputProblem);
        Send(0, 4);
        Eventually("1");
    }

    [Fact]
    public void LostConnection_TellsThatTheOutputCanBeOn()
    {
        Add();
        Start();
        Send(0, 4);
        Eventually("1");
        _isConnected = false;
        _alarms.EndRun();
        Assert.StartsWith("DIO3 is possibly still HIGH", Assert.Single(_leftOn));
        _alarms.EndRun();
        Assert.Single(_leftOn);
    }

    /// <summary>
    /// A dead WiFi link is silent before the app notices, and the level for silence goes into it without an error.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SilenceBeforeTheLostConnection_TellsItToo_ButNotAfterANewSample(bool hasNewSample, bool saysItIsConnected)
    {
        using var test = new AlarmOutputTests(TimeSpan.FromSeconds(1.5));
        test.Add();
        test.Start();
        test.Send(0, 4);
        test.Eventually("1");
        test.Eventually("1", "0");
        if (hasNewSample)
        {
            test._device.SendFrame();
            test.Send(0, 1);
            Assert.True(SpinWait.SpinUntil(() => test._alarms.Outputs.TaskOf(AlarmOutputs.KeyOf(test._pin)) is OutputRuleTask { IsSilent: false }, TimeSpan.FromSeconds(10)));
        }

        // A device that the app gives up can still say that it is connected (seen on a board).
        test._isConnected = saysItIsConnected;
        test._alarms.EndRun();
        Assert.Equal(hasNewSample ? 0 : 1, test._leftOn.Count);
    }

    /// <summary>
    /// The link of the board with the output died, and its silence is too short for the alarm, or the input of the alarm
    /// is on another board. LOW then goes into the dead link without an error.
    /// </summary>
    [Theory]
    [InlineData("stop")]
    [InlineData("disconnect")]
    [InlineData("off")]
    [InlineData("suspend")]
    public void BoardThatIsSilentAtTheEnd_TellsThatTheOutputCanBeOn(string how)
    {
        var alarm = Add();
        Start();
        Send(0, 4);
        Eventually("1");
        _device.SendFrame();
        _device.Cut();
        switch (how)
        {
            case "stop": _alarms.EndRun(); break;
            case "disconnect": _alarms.Outputs.Release("SN-RULE"); break;
            case "off": _alarms.ToggleCommand.Execute(alarm); break;
            case "suspend": _alarms.Outputs.Suspend(); break;
        }

        Assert.StartsWith("DIO3 is possibly still HIGH", Assert.Single(_leftOn));
        Assert.True(_pin.IsLevelUnknown);
        _alarms.EndRun();
        Assert.Single(_leftOn);
    }

    /// <summary>The alarm itself switched back while the board was silent. What counts is if the board sent something after that.</summary>
    [Theory]
    [InlineData(OutputAtStop.Low, false, true)]
    [InlineData(OutputAtStop.Low, true, true)]
    [InlineData(OutputAtStop.Low, false, false)]
    [InlineData(OutputAtStop.Low, true, false)]
    [InlineData(OutputAtStop.Keep, false, true)]
    [InlineData(OutputAtStop.Keep, true, true)]
    public void AlarmThatSwitchesBackOnASilentBoard_TellsItAtTheEnd_ButNotAfterANewFrame(OutputAtStop atStop, bool hasNewFrame, bool isConnected)
    {
        Add(atStop: atStop);
        Start();
        Send(0, 4);
        Eventually("1");
        _device.SendFrame();
        _device.Cut();
        Send(0, 1);
        Eventually("1", "0");
        _alarms.CheckTasks();
        Assert.Empty(_leftOn);
        if (hasNewFrame) { _device.SendFrame(); }

        _isConnected = isConnected;
        _alarms.EndRun();
        Assert.Equal(hasNewFrame ? 0 : 1, _leftOn.Count);
    }

    /// <summary>The alarm looks at another board, which goes on. The user hears of the output some seconds later, and not only at the stop.</summary>
    [Fact]
    public void AlarmThatSwitchesBackOnASilentBoard_TellsItAfterSomeSeconds()
    {
        using var test = new AlarmOutputTests(TimeSpan.FromSeconds(1.5));
        test.Add();
        test.Start();
        test.Send(0, 4);
        test.Eventually("1");
        test._device.SendFrame();
        test._device.Cut();
        test.Send(0, 1);
        test.Eventually("1", "0");
        test._alarms.CheckTasks();
        Assert.Empty(test._leftOn);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            test.Send(0, 1);
            test._alarms.CheckTasks();
            return test._leftOn.Count > 0;
        }, TimeSpan.FromSeconds(10)));
        Assert.StartsWith("DIO3 is possibly still HIGH", Assert.Single(test._leftOn));
    }

    /// <summary>The input goes on past its limit and back, on another board. Each switch must not start the time again.</summary>
    [Fact]
    public void AlarmThatGoesOnSwitchingASilentBoard_TellsItOneTime_AndTheLevelThatCanStayOnAtTheEnd()
    {
        using var test = new AlarmOutputTests(TimeSpan.FromSeconds(2));
        test.Add();
        test.Start();
        test.Send(0, 1);
        test.Eventually("0");
        test._device.SendFrame();
        test._device.Cut();
        List<string> levels = ["0"];
        for (var i = 0; i < 7; i++)
        {
            test.Send(0, i % 2 == 0 ? 4 : 1);
            levels.Add(i % 2 == 0 ? "1" : "0");
            test.Eventually([.. levels]);
            test._alarms.CheckTasks();
        }

        Assert.Single(test._leftOn);
        Assert.True(test._pin.IsLevelUnknown);
        test._alarms.EndRun();
        Assert.Single(test._leftOn, text => text.StartsWith("DIO3 is possibly still HIGH", StringComparison.Ordinal));
        Assert.Equal(test._leftOn.Distinct(), test._leftOn);
    }

    /// <summary>
    /// Two boards: the input is on one that goes on, and the other one with the output loses its power and comes back.
    /// The app starts no stream on it then, so nothing confirms a level (seen on two boards). A second cut is told too.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BoardThatIsConnectedAgain_IsUnknownUntilItSends_AndEachCutIsToldOneTime(bool switchesWhileItIsGone)
    {
        using var test = new AlarmOutputTests(TimeSpan.FromSeconds(1.5));
        test.Add();
        test.Start();
        test.Send(0, 1);
        test.Eventually("0");
        test._device.SendFrame();
        test._device.Cut();
        test.Send(0, 4);
        test.Eventually("0", "1");
        test.Send(0, 1);
        test.Eventually("0", "1", "0");
        Assert.True(SpinWait.SpinUntil(() =>
        {
            test.Send(0, 1);
            test._alarms.CheckTasks();
            return test._leftOn.Count > 0;
        }, TimeSpan.FromSeconds(10)));
        Assert.True(test._pin.IsLevelUnknown);

        // The app gives the board up, and the alarm goes on switching.
        test._isConnected = false;
        if (switchesWhileItIsGone)
        {
            test.Send(0, 4);
            Assert.True(SpinWait.SpinUntil(() =>
            {
                test._alarms.Outputs.Refresh();
                return test._alarms.Outputs.ProblemOf(AlarmOutputs.KeyOf(test._pin)).Length > 0;
            }, TimeSpan.FromSeconds(10)));
        }

        Assert.StartsWith("DIO3 is possibly still HIGH", Assert.Single(test._leftOn));

        test._again = new LinkedDevice { DeviceSerialNo = "SN-RULE" };
        var pin = test._again.AddDigitalChannel(3, "DIO3");
        pin.IsOutput = true;
        test._isConnected = true;
        test._alarms.CheckTasks();
        Assert.True(pin.IsLevelUnknown);
        // A frame alone does not say that this board got the level from before the cut: it can have restarted.
        test._again.SendFrame();
        test._alarms.CheckTasks();
        Assert.True(pin.IsLevelUnknown);
        foreach (var isHigh in new[] { false, true })
        {
            test.Send(0, isHigh ? 4 : 1);
            var sent = isHigh ? "1" : "0";
            SpinWait.SpinUntil(() =>
            {
                test._alarms.Outputs.Refresh();
                return LevelsIn(test._again.Sent, 3).LastOrDefault() == sent;
            }, TimeSpan.FromSeconds(3));
            test._alarms.CheckTasks();
            Assert.True(pin.IsLevelUnknown);
        }

        Assert.Single(test._leftOn);
        if (switchesWhileItIsGone)
        {
            test._isConnected = false;
            test._alarms.EndRun();
            Assert.Equal(2, test._leftOn.Count);
            Assert.StartsWith("DIO3 is possibly still HIGH", test._leftOn[1]);
            return;
        }

        // A REC during a preview starts its stream.
        test._again.SendFrame();
        test._alarms.CheckTasks();
        Assert.True(pin.IsLevelHigh);
        test._alarms.EndRun();
        Assert.True(pin.IsLevelLow);
        Assert.Single(test._leftOn);

        // Between two runs the board comes back again: the new run knows nothing of that.
        test._again.Dispose();
        test._again = new LinkedDevice { DeviceSerialNo = "SN-RULE" };
        pin = test._again.AddDigitalChannel(3, "DIO3");
        pin.IsOutput = true;
        test._alarms.CheckTasks();
        Assert.False(pin.IsLevelUnknown);
        test.Start();
        test.Send(0, 4);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            test._alarms.Outputs.Refresh();
            return pin.IsLevelHigh;
        }, TimeSpan.FromSeconds(5)));
        test._alarms.CheckTasks();
        Assert.False(pin.IsLevelUnknown);
    }

    /// <summary>The board confirmed LOW, and no frame came after the HIGH. The HIGH possibly went through, and the last LOW cannot.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConnectionLostBeforeTheNextFrame_TellsThatTheOutputCanBeOn(bool hasFrameAfterHigh)
    {
        Add();
        Start();
        Send(0, 1);
        Eventually("0");
        _device.SendFrame();
        Send(0, 4);
        Eventually("0", "1");
        if (hasFrameAfterHigh) { _device.SendFrame(); }
        _isConnected = false;
        _alarms.EndRun();
        Assert.StartsWith("DIO3 is possibly still HIGH", Assert.Single(_leftOn));
    }

    /// <summary>
    /// After 5 s of silence the app gives the output its level. It told the user that LOW is not sure only when it gave
    /// the board up, up to 28 s later, and showed LOW until then (seen on a board).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LevelForSilence_IsToldAtOnceAndShownAsUnknown_UntilTheBoardSendsAgain(bool comesBack)
    {
        using var test = new AlarmOutputTests(TimeSpan.FromSeconds(1.5));
        test.Add();
        test.Start();
        test.Send(0, 4);
        test.Eventually("1");
        test._device.SendFrame();
        test._device.Cut();
        test._alarms.CheckTasks();
        Assert.Empty(test._leftOn);
        test.Eventually("1", "0");
        test._alarms.CheckTasks();
        test._alarms.CheckTasks();
        Assert.StartsWith("DIO3 is possibly still HIGH", Assert.Single(test._leftOn));
        Assert.True(test._pin.IsLevelUnknown);
        if (comesBack)
        {
            test._device.SendFrame();
            test._alarms.CheckTasks();
            Assert.True(test._pin.IsLevelLow);
        }

        test._alarms.EndRun();
        Assert.Single(test._leftOn);
        Assert.Equal(!comesBack, test._pin.IsLevelUnknown);
    }

    /// <summary>A normal stop: the board sent its last frame a moment ago, possibly before the last switch.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BoardThatSends_IsNotCalledStillOn(bool switchesBackFirst)
    {
        Add();
        Start();
        Send(0, 4);
        Eventually("1");
        _device.SendFrame();
        if (switchesBackFirst)
        {
            Send(0, 1);
            Eventually("1", "0");
        }

        _alarms.EndRun();
        Assert.Empty(_leftOn);
        Assert.True(_pin.IsLevelLow);
    }

    /// <summary>The user took the pin over, so the alarm has nothing to tell.</summary>
    /// <summary>A board without an input in the run sends nothing, so a power cut before the stop shows nothing (seen on two boards).</summary>
    [Theory]
    [InlineData("answers")]
    [InlineData("answers late")]
    [InlineData("has the old level first")]
    [InlineData("does not answer")]
    [InlineData("has the old level")]
    [InlineData("is disconnected by the user")]
    [InlineData("is switched by the user")]
    public async Task AfterTheRun_TheBoardIsAskedForTheLastLevel(string board)
    {
        using var test = new AlarmOutputTests(TimeSpan.FromSeconds(1));
        test.Add();
        test.Start();
        test.Send(0, 4);
        test.Eventually("1");
        var no = 0;
        test._device.Answer = pin => board switch
        {
            "answers late" when no++ > 0 => false,
            "has the old level first" => no++ == 0,
            "answers" or "is disconnected by the user" or "is switched by the user" => false,
            "has the old level" => true,
            _ => null,
        };
        test._alarms.EndRun();
        Assert.True(test._pin.IsLevelLow);
        if (board == "is disconnected by the user")
        {
            test._alarms.Outputs.Release("SN-RULE");
            test._device.Answer = _ => null;
        }

        if (board == "is switched by the user") { test._pin.IsDigitalOn = true; }
        await test._alarms.Outputs.Asking;

        var isLeft = board is "does not answer" or "has the old level";
        Assert.Equal(board == "does not answer", test._pin.IsLevelUnknown);
        Assert.Equal(isLeft ? 1 : 0, test._leftOn.Count);
        if (isLeft) { Assert.StartsWith("DIO3 is possibly still HIGH", test._leftOn[0]); }
        Assert.Equal(board is "is switched by the user" or "has the old level", test._pin.IsLevelHigh);
        Assert.Equal(board == "is disconnected by the user", test._device.Questions == 0);
    }

    /// <summary>The output had its level before the run, and the link was dead already at the first LOW of the alarm.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(null, true)]
    [InlineData(false, false)]
    public async Task OutputThatWasOnBeforeTheRun_IsCalledPossiblyOn(bool? before, bool isTold)
    {
        using var test = new AlarmOutputTests(TimeSpan.FromSeconds(1));
        test._pin.ShowLevelOfBoard(before);
        test.Add();
        test.Start();
        test.Send(0, 1);
        test.Eventually("0");
        test._device.Answer = _ => null;
        test._alarms.EndRun();
        await test._alarms.Outputs.Asking;

        Assert.True(test._pin.IsLevelUnknown);
        Assert.Equal(isTold ? 1 : 0, test._leftOn.Count);
    }

    [Fact]
    public void PinThatBecameAnInput_IsNotCalledStillOn()
    {
        Add();
        Start();
        Send(0, 4);
        Eventually("1");
        _pin.IsOutput = false;
        _alarms.EndRun();
        Assert.Empty(_leftOn);
    }

    [Fact]
    public void Editor_HasTheOutputsOnly_AndKeepsAPinThatIsNotConnected()
    {
        var alarm = Add(atStop: OutputAtStop.Keep);
        Assert.Equal(["No output", "DIO3"], _alarms.EditOutputs.Select(c => c.Label));

        _isConnected = false;
        _alarms.BeginEditCommand.Execute(alarm);
        Assert.Equal("DIO3", _alarms.EditOutput?.Label);
        _alarms.SaveCommand.Execute(null);
        Assert.Equal(new AlarmOutput(new SignalKey("SN-RULE", "DIO3"), "DIO3", AtStop: OutputAtStop.Keep), alarm.Definition.Output);

        _alarms.BeginAdd();
        Assert.True(_alarms.HasNoOutputs);
        Assert.False(_alarms.HasEditOutput);
    }

    /// <summary>The two alarms of a thermostat. The worker can get both crossings at one time, and the later one wins.</summary>
    [Theory]
    [InlineData(0, 4, 1, true)]
    [InlineData(0, 1, 4, false)]
    [InlineData(1, 4, 1, true)]
    [InlineData(1, 1, 4, false)]
    public void TwoAlarmsOnOneOutput_SeeTheSamplesInTheOrderOfTime(int signalAbove, double first, double second, bool isHigh)
    {
        var rules = new[]
        {
            (_signals[0].Key, new Daqifi.Core.Automation.OutputRule(Daqifi.Core.Automation.LimitSide.Below, 2, 0, true, false, false)),
            (_signals[signalAbove].Key, new Daqifi.Core.Automation.OutputRule(Daqifi.Core.Automation.LimitSide.Above, 3, 0, false, false, false)),
        };
        // The engine keeps samples only while it has a task.
        _alarms.BeginAdd(_signals[0]);
        _alarms.EditLevel = "9";
        _alarms.SaveCommand.Execute(null);
        // Both orders of the rules: neither may win because of its place.
        foreach (var order in new[] { rules, [.. rules.Reverse()] })
        {
            // Not added to the engine, so its worker does not run it in the middle of the samples.
            var task = new OutputRuleTask(order, TimeSpan.FromMinutes(1), () => { });
            _engine.StartRun();
            task.Begin(_engine);
            foreach (var value in new[] { first, second })
            {
                // More than one block for one signal, and a crossing in the last sample of each part.
                for (var i = 0; i < 700; i++) { Send(0, 2.5); }
                Send(value > 3 ? signalAbove : 0, value);
            }

            task.RunOnce(_engine);
            Assert.Equal(isHigh, task.TakeLevel());
        }
    }

    /// <summary>The file of an app from before this has neither part, and that app must read the file of this one.</summary>
    [Fact]
    public void Settings_KeepTheActions_AndReadAFileWithoutThem()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = Path.Combine(folder, "lab.json");
            var store = new SignalLabSettingsStore(path);
            var definition = new AlarmDefinition(new SignalKey("SN1", "AI3"), "Motor", AlarmKind.Above, 3,
                Output: new AlarmOutput(new SignalKey("SN1", "DIO1"), "Fan", IsHigh: false, SwitchesBack: false, OutputAtStop.High), StartsRecording: true);
            store.Save(new SignalLabSettings { Alarms = [definition] });
            Assert.Equal([definition], store.Load().Alarms);

            File.WriteAllText(path, """{"Alarms":[{"Signal":{"DeviceSerial":"SN1","Name":"AI3"},"Name":"Motor","Kind":"Above","Level":3}]}""");
            Assert.Equal([new AlarmDefinition(new SignalKey("SN1", "AI3"), "Motor", AlarmKind.Above, 3)], store.Load().Alarms);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private AlarmViewModel Add(OutputAtStop atStop = OutputAtStop.Low, AlarmKind kind = AlarmKind.Above, bool switchesBack = true)
    {
        _alarms.BeginAdd(_signals[0]);
        _alarms.EditKind = AlarmsViewModel.KindChoices.First(c => c.Value == kind);
        _alarms.EditOutputBack = AlarmsViewModel.BackChoices.First(c => c.Value == switchesBack);
        _alarms.EditLevel = "3";
        _alarms.EditOutput = _alarms.EditOutputs[1];
        _alarms.EditOutputStop = AlarmsViewModel.StopChoices.First(c => c.Value == atStop);
        _alarms.SaveCommand.Execute(null);
        Assert.Equal(string.Empty, _alarms.EditError);
        return _alarms.Alarms[^1];
    }

    private void Start()
    {
        _engine.StartRun();
        _alarms.StartRun();
    }

    private void Send(int signal, params double[] values)
    {
        foreach (var value in values)
        {
            _engine.Log(new DataSample
            {
                DeviceSerialNo = _signals[signal].Key.DeviceSerial, ChannelName = _signals[signal].Key.Name, Value = value, TimestampTicks = _tick += 10_000,
            });
        }
    }

    /// <summary>The levels that went to DIO3.</summary>
    private List<string> Levels() => LevelsIn(_device.Sent.Skip(_sentBefore), 3);

    internal static List<string> LevelsIn(IEnumerable<string> commands, int pin) =>
        [.. commands.Where(c => c.Contains("DIO:PORT:STAT", StringComparison.OrdinalIgnoreCase) && c.Split(' ')[^1].StartsWith($"{pin},", StringComparison.Ordinal))
            .Select(c => c.Trim().Split(',')[^1])];

    private void Eventually(params string[] levels) => Assert.True(SpinWait.SpinUntil(() =>
    {
        _alarms.Outputs.Refresh();
        return Levels().SequenceEqual(levels);
    }, TimeSpan.FromSeconds(10)), $"DIO3 got {string.Join(", ", Levels())}, and not {string.Join(", ", levels)}.");
}

/// <summary>The whole way, with the simulated board: what the board gets, and before what.</summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class AlarmOutputOnABoardTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnThePhone_TheBoardGetsTheLastLevel_BeforeTheConnectionEnds(bool isDisconnect)
    {
        var commands = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var behaviour = new SimulatedBoard.Behaviour(IsDemo: true);
        new Thread(() => SimulatedBoard.Serve(listener, () => behaviour, commands.Enqueue)) { IsBackground = true }.Start();
        using var shell = new MobileShellViewModel { PostToUiThread = action => action() };
        shell.ManualIp = "127.0.0.1";
        shell.ManualPort = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await shell.ManualConnectCommand.ExecuteAsync(null);
        await Eventually.True(() => shell.IsConnected);
        var alarms = shell.SignalLab.Alarms;
        var leftOn = new List<string>();
        alarms.Outputs.LeftOn += leftOn.Add;
        var pin = (DigitalChannel)alarms.Outputs.Pins().First(p => p is DigitalChannel { Index: 3 });
        pin.IsOutput = true;
        await Eventually.True(() => pin.IsOutput);
        shell.StreamToggleCommand.Execute(null);
        await Eventually.True(() => shell.IsStreaming);

        // Its heart beat is never under 3 V.
        alarms.BeginAdd(shell.SignalLab.Signals[0]);
        alarms.EditLevel = "3";
        alarms.EditOutput = alarms.EditOutputs[1];
        alarms.SaveCommand.Execute(null);
        await Eventually.True(() =>
        {
            alarms.Outputs.Refresh();
            return AlarmOutputTests.LevelsIn(commands, 3) is [.., "1"];
        });

        if (isDisconnect) { shell.DisconnectCommand.Execute(null); }
        else { shell.StreamToggleCommand.Execute(null); }

        await Eventually.True(() => AlarmOutputTests.LevelsIn(commands, 3) is [.., "0"]);
        if (!isDisconnect)
        {
            await alarms.Outputs.Asking;
            Assert.Contains(commands, c => c.EndsWith("DIO:PORt:STATe?", StringComparison.Ordinal));
            Assert.True(pin.IsLevelLow);
        }

        Assert.Empty(leftOn);
        shell.DisconnectCommand.Execute(null);
        await Eventually.True(() => commands.Contains("disconnected"));
        Assert.Equal("0", AlarmOutputTests.LevelsIn(commands, 3)[^1]);
        listener.Stop();
    }
}
