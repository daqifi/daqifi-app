using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Logger;

namespace Daqifi.Desktop.Assistant;

// The action that the assistant started, and the question about it. There is one of each at a time.
public sealed partial class AssistantViewModel
{
    /// <summary>How long the person has for an answer. After that it is a no.</summary>
    internal static readonly TimeSpan AnswerTime = TimeSpan.FromMinutes(2);

    /// <summary>How long a call waits for the end of its action. Some assistants give up a call after a minute, or sooner.</summary>
    internal TimeSpan CallWait { get; set; } = TimeSpan.FromSeconds(25);

    internal const string AppClosed = "The app closed before the end of the test.";

    /// <summary>What a recording says when its test was stopped.</summary>
    internal string WhyStopped { get; private set; } = "The person pressed STOP.";

    private TaskCompletionSource<bool>? _answer;
    private AssistantWork? _work;
    private int _lastWork;
    private Guid? _ownRecording;

    private AssistantOutputs? _outputs;

    internal AssistantOutputs Outputs => _outputs ??= new AssistantOutputs(() => Time, TellLeftOn);

    [ObservableProperty]
    private AssistantQuestion? _question;

    /// <summary>The recording that runs is one that the assistant started. A recording of the person goes on at a STOP.</summary>
    internal bool OwnsRecording =>
        _shell.IsRecording && _ownRecording is { } own && LoggingManager.Instance.Session?.RecordingId == own;

    internal ActionStatus? WorkStatus => _work?.Status;

    /// <summary>The recording that started now is the assistant's.</summary>
    internal void TakeRecording() => _ownRecording = LoggingManager.Instance.Session?.RecordingId;

    /// <summary>Starts an action, and waits a while for its end. On the UI thread.</summary>
    /// <param name="run">The action, on the UI thread. It gives the message for the assistant, and what it found.</param>
    internal async Task<object> RunWorkAsync(string action, Func<AssistantWork, Task<(string Message, TestRun? Result)>> run, CancellationToken cancellationToken)
    {
        // One that a STOP overtook: the call came before it, and its turn on the UI thread after it.
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfBusy();
        var work = new AssistantWork($"action-{++_lastWork}", action);
        _work = work;
        work.Task = DoAsync(work, run);
        return await WaitForWorkAsync(work, cancellationToken);
    }

    internal void ThrowIfBusy()
    {
        if (_work is { Task.IsCompleted: false } busy)
        {
            throw new AssistantRefusal($"DAQiFi still works on '{busy.Status.Action}' ({busy.Status.ActionId}). Wait for it with check_action.");
        }
    }

    internal Task<object> CheckWorkAsync(string actionId, CancellationToken cancellationToken) =>
        _work is { } work && work.Status.ActionId == actionId
            ? WaitForWorkAsync(work, cancellationToken)
            : throw new AssistantRefusal(_work is { } last
                ? $"DAQiFi knows only its last action, {last.Status.ActionId}."
                : "DAQiFi has no action with this id.");

    private async Task<object> WaitForWorkAsync(AssistantWork work, CancellationToken cancellationToken)
    {
        // A question is news: the assistant must tell the person to look at the app, so this does not wait for the answer
        // in the first call. The next ones do.
        var news = work.IsQuestionTold ? work.Task : Task.WhenAny(work.Task, work.Asked.Task);
        await Task.WhenAny(news, Task.Delay(CallWait, Time, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        if (work.Status.State == ActionState.WaitingForUser) { work.IsQuestionTold = true; }
        return work.Status;
    }

    private async Task DoAsync(AssistantWork work, Func<AssistantWork, Task<(string Message, TestRun? Result)>> run)
    {
        ActionState state;
        string message;
        TestRun? result = null;
        try
        {
            (message, result) = await run(work);
            state = work.Stop.IsCancellationRequested ? ActionState.Stopped : result is { EndedEarly: true } ? ActionState.Failed : ActionState.Done;
        }
        catch (AssistantDeclined declined)
        {
            (state, message) = (ActionState.Declined, declined.Message);
        }
        catch (OperationCanceledException)
        {
            (state, message) = (ActionState.Stopped, "The person stopped it.");
        }
        catch (AssistantRefusal refusal)
        {
            (state, message) = (ActionState.Failed, refusal.Message);
        }
        catch (Exception ex)
        {
            // An error goes to Sentry, and the name of the action can have the name of a test. The note below has it, for the log.
            _logger.Error(ex, "An action of the AI assistant failed.");
            (state, message) = (ActionState.Failed, "DAQiFi could not do this because of an error. The log of the app has the details.");
        }

        work.Status = work.Status with { State = state, Message = message, Result = result };
        Note($"{work.Status.Action}: {state switch { ActionState.Done => "done", ActionState.Declined => "declined", ActionState.Stopped => "stopped", _ => "failed" }}");
    }

    /// <summary>Asks the person. It returns only after a yes, and throws for a no, no answer and a STOP.</summary>
    internal async Task AskAsync(AssistantWork work, AssistantQuestion question)
    {
        var before = work.Status;
        var answer = _answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        work.Status = before with { State = ActionState.WaitingForUser, Message = "DAQiFi shows a question. Tell the person to look at the app. Then call check_action." };
        work.Asked.TrySetResult();
        Question = question;
        try
        {
            var first = await Task.WhenAny(answer.Task, Task.Delay(AnswerTime, Time, work.Stop.Token));
            work.Stop.Token.ThrowIfCancellationRequested();
            if (first != answer.Task) { throw new AssistantDeclined("Nobody answered the question in DAQiFi, so nothing was done."); }
            if (!await answer.Task) { throw new AssistantDeclined("The person said no, so nothing was done. Ask them what they want."); }
        }
        finally
        {
            if (_answer == answer) { (_answer, Question) = (null, null); }
        }

        work.Status = before;
    }

    [RelayCommand]
    private void AnswerYes() => _answer?.TrySetResult(true);

    [RelayCommand]
    private void AnswerNo() => _answer?.TrySetResult(false);

    /// <summary>Ends everything that the assistant started. What it recorded is saved.</summary>
    private void EndWork()
    {
        // The levels go out at once. What the boards say comes later, and then the person hears about an output that stayed on.
        _ = Outputs.ReleaseAsync();
        if (OwnsRecording) { _shell.IsRecording = false; }
        _ownRecording = null;
        if (_work is { Task.IsCompleted: false } work) { work.Stop.Cancel(); }
    }

    /// <summary>
    /// The program of the assistant is gone. A test that the person allowed goes on to its end, and then nobody looks after
    /// the outputs. A question goes away: nobody waits for what it is about.
    /// </summary>
    private async void ReleaseWhenWorkEnds()
    {
        if (Question is not null) { _work?.Stop.Cancel(); }
        if (_work is { } work) { await work.Task; }
        if (!IsConnected) { _ = Outputs.ReleaseAsync(); }
        IsFinishing = false;
    }

    /// <summary>Tells the person about outputs that possibly did not get their level for the end.</summary>
    internal void TellLeftOn(IReadOnlyList<string> outputs)
    {
        if (outputs.Count == 0) { return; }
        _shell.AddAppNotification(
            $"The device did not confirm the end of what {Name} switched. Possibly still on: {string.Join(", ", outputs)}. Check what is connected to it.");
    }
}

/// <summary>One action of the assistant.</summary>
internal sealed class AssistantWork(string id, string action)
{
    public ActionStatus Status { get; set; } = new() { ActionId = id, Action = action, State = ActionState.Running, Message = "It runs. Call check_action to wait for its end." };

    /// <summary>The person pressed STOP, or the app closes.</summary>
    public CancellationTokenSource Stop { get; } = new();

    public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The assistant knows that the app asks.</summary>
    public bool IsQuestionTold { get; set; }

    public Task Task { get; set; } = Task.CompletedTask;
}

/// <summary>The person did not say yes.</summary>
internal sealed class AssistantDeclined(string message) : Exception(message);
