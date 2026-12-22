using Avalonia.Threading;
using Daqifi.Desktop.Helpers;
using Xunit;

namespace Daqifi.Avalonia.Tests.Helpers;

/// <summary>
/// The rules of <see cref="UiThread"/>. This process has no Avalonia application; HeadlessBench's
/// LOGGED-KEYS/ui-thread check covers <see cref="UiThread.App"/> in a running one.
/// </summary>
public sealed class UiThreadTests
{
    [Fact]
    public async Task Without_an_app_two_threads_both_run_their_actions_inline()
    {
        // Two threads, as the dispatcher can belong to one of them at most.
        for (var i = 0; i < 2; i++)
        {
            var inline = Task.Factory.StartNew(() =>
            {
                var caller = Environment.CurrentManagedThreadId;
                var ranOn = new List<int>();
                UiThread.App.Invoke(() => ranOn.Add(Environment.CurrentManagedThreadId));
                UiThread.App.RunOrPost(() => ranOn.Add(Environment.CurrentManagedThreadId));
                var async = UiThread.App.InvokeAsync(() => ranOn.Add(Environment.CurrentManagedThreadId));
                return UiThread.App.IsCurrent && async.IsCompletedSuccessfully &&
                       ranOn.SequenceEqual([caller, caller, caller]);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            Assert.True(await inline.WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }

    [Fact]
    public void RunOrPost_runs_now_on_the_ui_thread_and_queues_from_another_thread()
    {
        var ui = new TestUiThread();
        var ran = new List<string>();

        ui.RunOrPost(() => ran.Add("from another thread"));
        Assert.Empty(ran);

        ui.Invoke(() => ui.RunOrPost(() => ran.Add("from the UI thread")));
        Assert.Equal(["from the UI thread"], ran);

        ui.RunPosted();
        Assert.Equal(["from the UI thread", "from another thread"], ran);
    }

    [Fact]
    public void RunOrPost_drops_the_action_when_the_dispatcher_is_shutting_down()
    {
        var ran = false;

        new ShutDownUiThread().RunOrPost(() => ran = true);

        Assert.False(ran);
    }

    [Fact]
    public void RunOrPost_does_not_hide_an_exception_of_an_action_that_it_runs_now()
    {
        var ui = new TestUiThread();

        Assert.Throws<InvalidOperationException>(
            () => ui.Invoke(() => ui.RunOrPost(() => throw new InvalidOperationException())));
    }

    private sealed class ShutDownUiThread : UiThread
    {
        public override bool IsCurrent => false;
        public override void Post(Action action, DispatcherPriority priority = default) =>
            throw new InvalidOperationException("shut down");
        public override void Invoke(Action action) => throw new InvalidOperationException("shut down");
        public override Task InvokeAsync(Action action, DispatcherPriority priority = default) =>
            throw new InvalidOperationException("shut down");
    }
}
