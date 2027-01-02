using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Assistant;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.Assistant;

/// <summary>The switch, the bar and the questions. The whole flow with a board is in the HeadlessBench state "assistant".</summary>
[Collection(AppHostCollection.Name)]
public sealed class AssistantViewModelTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("dq-ai-").FullName;
    private readonly DaqifiViewModel _shell;
    private readonly AssistantViewModel _assistant;
    private int _done;

    public AssistantViewModelTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _shell = new DaqifiViewModel(new NullDialogService());
        _assistant = Create();
    }

    public void Dispose()
    {
        _assistant.Dispose();
        _shell.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private readonly RecordingAppLogger _log = new();

    private AssistantViewModel Create() => new(_shell, _directory, _log) { UiThread = new TestUiThread { PostTo = run => run() } };

    private AssistantLink Link() => new(AssistantEndpoint.NameFor(_directory), () => "Claude");

    private async Task ConnectAsync(AssistantLink link)
    {
        await Eventually.True(async () => (await link.CallAsync("get_app_status", default, default)).Error is null);
        await Eventually.True(() => _assistant.IsConnected);
    }

    /// <summary>An action that asks before it does its work.</summary>
    private async Task<ActionStatus> AskAsync() => (ActionStatus)await _assistant.RunWorkAsync("Switch", async work =>
    {
        await _assistant.AskAsync(work, new AssistantQuestion("Switch?", ["DIO0 goes to HIGH"], "SWITCH", false));
        _done++;
        return ("Switched.", null);
    }, default);

    private async Task<ActionStatus> CheckAsync(ActionStatus action) => (ActionStatus)await _assistant.CheckWorkAsync(action.ActionId, default);

    [Fact]
    public async Task INV_AI_1_Nobody_can_connect_until_the_person_turns_it_on()
    {
        _assistant.Start();
        Assert.False(_assistant.IsAllowed);
        await using var link = Link();
        Assert.Equal(AssistantLink.NotRunning, (await link.CallAsync("get_app_status", default, default)).Error);

        _assistant.IsAllowed = true;
        await ConnectAsync(link);

        Assert.Equal("Claude is connected", _assistant.Headline);
        Assert.True(_assistant.IsBarShown);
        // The next start of the app has it on.
        _assistant.Dispose();
        using var next = Create();
        next.Start();
        Assert.True(next.IsAllowed);
    }

    [Fact]
    public async Task INV_AI_4_Stop_ends_the_connection_and_the_question_and_turns_the_access_off()
    {
        _assistant.IsAllowed = true;
        await using var link = Link();
        await ConnectAsync(link);
        var asked = await AskAsync();
        Assert.Equal(ActionState.WaitingForUser, asked.State);

        _assistant.StopAssistantCommand.Execute(null);

        Assert.False(_assistant.IsConnected);
        Assert.False(_assistant.IsAllowed);
        Assert.Equal(ActionState.Stopped, (await CheckAsync(asked)).State);
        Assert.Null(_assistant.Question);
        Assert.Equal(0, _done);
        Assert.NotNull((await link.CallAsync("get_app_status", default, default)).Error);

        // The second click of a double click must not hit what is under the bar.
        Assert.True(_assistant.IsBarShown);
        Assert.Equal("You stopped Claude", _assistant.Headline);
        Assert.False(_assistant.StopAssistantCommand.CanExecute(null));
        using var next = Create();
        next.Start();
        Assert.False(next.IsAllowed);
        await _assistant.BarEnd;
        Assert.False(_assistant.IsBarShown);
    }

    [Fact]
    public void INV_AI_10_A_test_that_the_end_of_the_app_ended_does_not_say_that_the_person_stopped_it()
    {
        Assert.Equal("The person pressed STOP.", _assistant.WhyStopped);
        _assistant.Dispose();
        Assert.Equal("The app closed before the end of the test.", _assistant.WhyStopped);
    }

    [Theory]
    [InlineData(true, nameof(ActionState.Stopped), "You stopped Claude")]
    [InlineData(false, nameof(ActionState.Done), "Claude disconnected")]
    public async Task INV_AI_3_Stop_is_there_until_the_work_of_a_closed_assistant_ends(bool isStopped, string expected, string headline)
    {
        _assistant.IsAllowed = true;
        _assistant.CallWait = TimeSpan.Zero;
        var end = new TaskCompletionSource();
        ActionStatus running;
        await using (var link = Link())
        {
            await ConnectAsync(link);
            running = (ActionStatus)await _assistant.RunWorkAsync("Run a test", async work =>
            {
                await end.Task.WaitAsync(work.Stop.Token);
                return ("The test is done.", null);
            }, default);
        }

        await Eventually.True(() => !_assistant.IsConnected);
        Assert.Equal(ActionState.Running, running.State);
        Assert.True(_assistant.IsBarShown);
        Assert.Equal("Claude disconnected, its work goes on", _assistant.Headline);
        Assert.Equal("Run a test", _assistant.Activity);
        Assert.True(_assistant.StopAssistantCommand.CanExecute(null));

        if (isStopped) { _assistant.StopAssistantCommand.Execute(null); }
        else { end.SetResult(); }

        await Eventually.True(() => !_assistant.StopAssistantCommand.CanExecute(null));
        await Eventually.True(() => _assistant.WorkStatus!.State.ToString() == expected);
        Assert.Equal(headline, _assistant.Headline);
        Assert.Equal(!isStopped, _assistant.IsAllowed);
        await _assistant.BarEnd;
        Assert.False(_assistant.IsBarShown);
    }

    [Theory]
    [InlineData(true, nameof(ActionState.Done), 1)]
    [InlineData(false, nameof(ActionState.Declined), 0)]
    public async Task INV_AI_5_The_work_waits_for_the_answer(bool isYes, string expected, int done)
    {
        var asked = await AskAsync();
        Assert.Equal(ActionState.WaitingForUser, asked.State);
        Assert.Equal(["DIO0 goes to HIGH"], _assistant.Question!.Lines);
        Assert.Equal(0, _done);
        var check = CheckAsync(asked);

        (isYes ? _assistant.AnswerYesCommand : _assistant.AnswerNoCommand).Execute(null);

        Assert.Equal(expected, (await check).State.ToString());
        Assert.Equal(done, _done);
        Assert.Null(_assistant.Question);
    }

    [Fact]
    public async Task INV_AI_5_No_answer_is_a_no()
    {
        _assistant.Time = new InstantTime();

        var asked = await AskAsync();
        await Eventually.True(async () => (await CheckAsync(asked)).State == ActionState.Declined);

        Assert.Equal(0, _done);
        Assert.Null(_assistant.Question);
    }

    [Fact]
    public async Task INV_AI_7_A_yes_is_for_one_question()
    {
        var first = await AskAsync();
        _assistant.AnswerYesCommand.Execute(null);
        Assert.Equal(ActionState.Done, (await CheckAsync(first)).State);

        // A click that comes with no question on the screen is not the answer to the next one.
        _assistant.AnswerYesCommand.Execute(null);
        var second = await AskAsync();

        Assert.Equal(ActionState.WaitingForUser, second.State);
        Assert.Equal(1, _done);
        await Assert.ThrowsAsync<AssistantRefusal>(() => AskAsync()); // one action at a time
    }

    [Fact]
    public async Task A_question_goes_away_with_the_assistant_that_asked()
    {
        _assistant.IsAllowed = true;
        var link = Link();
        await ConnectAsync(link);
        var asked = await AskAsync();

        await link.DisposeAsync();

        await Eventually.True(() => _assistant.Question is null && !_assistant.IsConnected);
        Assert.Equal(ActionState.Stopped, (await CheckAsync(asked)).State);
        Assert.True(_assistant.IsAllowed);
    }

    /// <summary>INV-AI-4: each end of the access gives an output its level for the end.</summary>
    [Theory]
    [InlineData("STOP")]
    [InlineData("the switch in the settings")]
    [InlineData("the assistant closes")]
    [InlineData("the app closes")]
    public async Task INV_AI_4_An_output_does_not_stay_on_after(string end)
    {
        using var board = new TalkingBoard { DeviceSerialNo = "SN-AI" };
        var pin = board.AddDigitalChannel(0, "DIO0");
        pin.IsOutput = true;
        _assistant.IsAllowed = true;
        await using var link = Link();
        await ConnectAsync(link);
        Assert.True(_assistant.Outputs.Set(pin, isHigh: true, after: false));

        switch (end)
        {
            case "STOP": _assistant.StopAssistantCommand.Execute(null); break;
            case "the switch in the settings": _assistant.IsAllowed = false; break;
            case "the assistant closes": await link.DisposeAsync(); break;
            default: _assistant.Dispose(); break;
        }

        if (end != "the assistant closes") { Assert.False(pin.IsDigitalOn); } // at once: the app can end after this
        await Eventually.True(() => !pin.IsDigitalOn);
        Assert.False(_assistant.Outputs.HasAny);
    }

    [Fact]
    public async Task An_error_of_the_app_is_a_failure_without_its_details()
    {
        var status = (ActionStatus)await _assistant.RunWorkAsync("Run the test Patient Smith", _ => throw new InvalidOperationException("secret"), default);

        Assert.Equal(ActionState.Failed, status.State);
        Assert.DoesNotContain("secret", status.Message);
        Assert.DoesNotContain("Smith", Assert.Single(_log.Errors)); // it goes to Sentry
    }

    [Fact]
    public void The_setup_starts_this_program_with_the_data_of_this_app()
    {
        Assert.Contains($" {AssistantEndpoint.Argument}", AssistantViewModel.ClaudeCodeSetup);
        Assert.Contains("DAQIFI_DATA_DIR=", AssistantViewModel.ClaudeCodeSetup); // the tests have their own data
        using var json = System.Text.Json.JsonDocument.Parse(AssistantViewModel.JsonSetup);
        var server = json.RootElement.GetProperty("mcpServers").GetProperty("daqifi");
        Assert.Equal(AssistantEndpoint.Program, server.GetProperty("command").GetString());
        Assert.Equal(AssistantEndpoint.Argument, server.GetProperty("args")[0].GetString());
    }

    /// <summary>Each wait is over at once.</summary>
    private sealed class InstantTime : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, TimeSpan.Zero, period);
    }
}
