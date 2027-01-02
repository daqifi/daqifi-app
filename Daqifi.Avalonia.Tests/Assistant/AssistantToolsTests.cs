using Daqifi.Avalonia.Tests.Channels;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Assistant;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.Assistant;

/// <summary>INV-AI-5 and INV-AI-7: a yes is for the output of the board in the question.</summary>
[Collection(AppHostCollection.Name)]
public sealed class AssistantToolsTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("dq-ai-").FullName;
    private readonly DaqifiViewModel _shell;
    private readonly AssistantViewModel _assistant;
    private readonly AssistantTools _tools;
    private readonly SignalLabEngine _engine = new();
    private readonly List<TalkingBoard> _boards = [];

    public AssistantToolsTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _shell = new DaqifiViewModel(new NullDialogService()) { SignalLab = new SignalLabViewModel(_engine) };
        _assistant = new AssistantViewModel(_shell, _directory, new RecordingAppLogger()) { UiThread = new TestUiThread { PostTo = run => run() } };
        _tools = new AssistantTools(_shell, _assistant);
    }

    public void Dispose()
    {
        // The tools turn an output on to read it back, and all tests share this list.
        foreach (var channel in _boards.SelectMany(b => b.DataChannels)) { LoggingManager.Instance.Unsubscribe(channel); }
        _shell.ConnectedDevices.Clear();
        _assistant.Dispose();
        _shell.Dispose();
        _engine.Dispose();
        foreach (var board in _boards) { board.Dispose(); }
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private DigitalChannel AddBoard(string name, string serial, int at = 0)
    {
        var board = new TalkingBoard { DeviceSerialNo = serial, FriendlyName = name };
        _boards.Add(board);
        board.AddAnalogInput(0, "AI0");
        var pin = board.AddDigitalChannel(0, "DIO0");
        pin.IsOutput = true;
        _shell.ConnectedDevices.Insert(at, board);
        return pin;
    }

    private Task<object> SwitchAsync(string output) =>
        _tools.SetOutputAsync(new SetOutputArgs { Output = output, Level = OutputLevel.High }, default);

    private Task<object> TestAsync(string output) => _tools.RunTestAsync(new RunTestArgs
    {
        Name = "Pump", Channels = ["Oven: AI0"], DurationSeconds = 1, OutputSteps = [new OutputStep { AtSeconds = 0, Output = output, Level = OutputLevel.High }],
    }, default);

    [Fact]
    public async Task The_question_names_the_board_of_the_pin()
    {
        var oven = AddBoard("Oven", "SN-1");
        var pump = AddBoard("Pump rig", "SN-2", at: 1);

        var asked = (ActionStatus)await SwitchAsync("Pump rig: DIO0");

        Assert.Equal("DIO0 of Pump rig goes to HIGH now.", _assistant.Question!.Lines[0]);
        _assistant.AnswerYesCommand.Execute(null);
        Assert.Equal(ActionState.Done, ((ActionStatus)await _assistant.CheckWorkAsync(asked.ActionId, default)).State);
        Assert.Equal((false, true), (oven.IsDigitalOn, pump.IsDigitalOn));
    }

    [Fact]
    public void A_recording_with_a_gap_or_left_out_data_or_an_early_end_is_not_complete()
    {
        static RecordingInfo Info(Action<LoggingSession> change)
        {
            var session = new LoggingSession { Name = "Run", Status = SessionStatus.Complete };
            change(session);
            return AssistantTools.Describe(session);
        }

        Assert.True(Info(_ => { }) is { IsComplete: true, Missing: null });
        Assert.True(Info(s => s.GapCount = 2) is { IsComplete: false, Missing: not null });
        Assert.True(Info(s => s.PartialSourceLogPath = "log.bin") is { IsComplete: false, Missing: not null });
        var both = Info(s => (s.GapCount, s.TestEndedEarly) = (2, "The person pressed STOP."));
        Assert.False(both.IsComplete);
        Assert.EndsWith("The test ended early. The person pressed STOP.", both.Missing);
        Assert.NotEqual("The test ended early. The person pressed STOP.", both.Missing);
    }

    [Fact]
    public async Task INV_AI_12_An_output_is_not_switched_when_the_board_does_not_say_so()
    {
        AddBoard("Oven", "SN-1");
        _boards[0].IsDead = true;
        var clock = new ManualClock();
        var asked = (ActionStatus)await SwitchAsync("DIO0");
        _assistant.Time = clock;
        _assistant.AnswerYesCommand.Execute(null);
        for (var i = 0; i < 1000 && _assistant.WorkStatus!.State is ActionState.Running or ActionState.WaitingForUser; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            clock.FireDueTimers();
            await Task.Delay(1);
        }

        Assert.Equal(asked.ActionId, _assistant.WorkStatus!.ActionId);
        Assert.Equal(ActionState.Failed, _assistant.WorkStatus.State);
        Assert.Contains("the board did not confirm it", _assistant.WorkStatus.Message, StringComparison.Ordinal);
    }

    /// <summary>INV-AI-7: no question for an output that the app must not switch.</summary>
    [Theory]
    [InlineData("an input", "DIO0 is an input. Only the person can make it an output")]
    [InlineData("PWM", "DIO0 gives PWM.")]
    [InlineData("an alarm", "Two must not switch one output.")]
    public async Task An_output_that_is_not_free_is_refused(string use, string why)
    {
        var pin = AddBoard("Oven", "SN-1");
        AddBoard("Pump rig", "SN-2", at: 1);
        switch (use)
        {
            case "an input": pin.IsOutput = false; break;
            case "PWM": pin.IsPwmEnabled = true; break;
            default:
                _shell.SignalLab!.Alarms.Alarms.Add(new AlarmViewModel(new AlarmDefinition(
                    new SignalKey("SN-1", "AI0"), "AI0", AlarmKind.Above, 3, Output: new AlarmOutput(AlarmOutputs.KeyOf(pin), pin.Name))));
                break;
        }

        foreach (var work in new[] { SwitchAsync, (Func<string, Task<object>>)TestAsync })
        {
            var end = (ActionStatus)await work("Oven: DIO0");
            Assert.Equal(ActionState.Failed, end.State);
            Assert.Contains(why, end.Message, StringComparison.Ordinal);
            Assert.Null(_assistant.Question);
        }

        Assert.False(pin.IsDigitalOn);
    }

    /// <summary>A test that could never pass is refused before the question.</summary>
    [Fact]
    public async Task A_test_that_cannot_end_well_is_refused()
    {
        AddBoard("Oven", "SN-1");
        Assert.Contains("must hold for 1 s or longer", await RefusalAsync(0.5), StringComparison.Ordinal);

        // The recording of a test goes on for up to 3 s after the test.
        (_shell.RecordingPlan.Amount, _shell.RecordingPlan.Unit) = ("10", RecordingPlan.Units[0]);
        _shell.RecordingPlan.Apply();
        Assert.Contains("a recording stops after 10 s", await RefusalAsync(0, seconds: 8), StringComparison.Ordinal);

        async Task<string> RefusalAsync(double at, double seconds = 1)
        {
            var end = (ActionStatus)await _tools.RunTestAsync(new RunTestArgs
            {
                Name = "Pump", Channels = ["AI0"], DurationSeconds = seconds, OutputSteps = [new OutputStep { AtSeconds = at, Output = "DIO0", Level = OutputLevel.High }],
            }, default);
            Assert.Equal(ActionState.Failed, end.State);
            Assert.Null(_assistant.Question);
            return end.Message;
        }
    }

    [Fact]
    public async Task INV_AI_5_A_recording_stays_after_a_no()
    {
        var recording = new LoggingSession { ID = 4711, Name = "Motor", RecordingId = Guid.NewGuid(), Status = SessionStatus.Complete };
        _shell.LoggedData.LoggingSessions.Add(recording);
        try
        {
            var asked = (ActionStatus)await _tools.DeleteRecordingAsync(new RecordingArgs { RecordingId = 4711 }, default);

            Assert.Equal(ActionState.WaitingForUser, asked.State);
            Assert.Equal("Motor", _assistant.Question!.Lines[0]);
            Assert.Contains(recording, _shell.LoggedData.LoggingSessions);
            _assistant.AnswerNoCommand.Execute(null);
            Assert.Equal(ActionState.Declined, ((ActionStatus)await _assistant.CheckWorkAsync(asked.ActionId, default)).State);
            Assert.Contains(recording, _shell.LoggedData.LoggingSessions);
        }
        finally
        {
            _shell.LoggedData.LoggingSessions.Remove(recording);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_yes_is_not_for_a_board_that_came_during_the_question(bool isTest)
    {
        var first = AddBoard("Oven", "SN-1");
        AddBoard("Pump rig", "SN-3", at: 1);
        var asked = (ActionStatus)await (isTest ? TestAsync("Oven: DIO0") : SwitchAsync("Oven: DIO0"));
        Assert.Equal("DAQiFi shows a question. Tell the person to look at the app. Then call check_action.", asked.Message);
        Assert.Contains(_assistant.Question!.Lines, line => line.Contains("DIO0 of Oven goes to HIGH", StringComparison.Ordinal));

        // Another board with the same name and the same pins: the question would read the same.
        _shell.ConnectedDevices.RemoveAt(0);
        var second = AddBoard("Oven", "SN-2");
        _assistant.AnswerYesCommand.Execute(null);

        var end = (ActionStatus)await _assistant.CheckWorkAsync(asked.ActionId, default);
        Assert.Equal(ActionState.Failed, end.State);
        Assert.StartsWith("The boards changed during the question", end.Message, StringComparison.Ordinal);
        Assert.Equal((false, false), (first.IsDigitalOn, second.IsDigitalOn));
        Assert.False(_shell.IsRecording);
    }
}
