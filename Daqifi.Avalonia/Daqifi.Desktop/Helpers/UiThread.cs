using Avalonia;
using Avalonia.Threading;

namespace Daqifi.Desktop.Helpers;

/// <summary>
/// The ways a class without a view reaches the UI thread. The class has it as an instance property
/// with the default <see cref="App"/>, so a test can replace it for one object, and tests that run in
/// parallel share nothing.
/// </summary>
// Downstream-only: no upstream counterpart.
public abstract class UiThread
{
    /// <summary>
    /// The UI thread of the app. With no Avalonia application, <see cref="IsCurrent"/> is true and
    /// <see cref="Invoke"/> and <see cref="InvokeAsync"/> run inline, because the dispatcher then
    /// belongs to the first thread that touched it and nothing pumps it, so an <c>Invoke</c> from
    /// another thread never returns.
    /// </summary>
    public static UiThread App { get; } = new AppUiThread();

    /// <summary>Whether the calling thread is the UI thread.</summary>
    public abstract bool IsCurrent { get; }

    /// <summary>Queues <paramref name="action"/>, also from the UI thread. Does not wait.</summary>
    public abstract void Post(Action action, DispatcherPriority priority = default);

    /// <summary>
    /// Runs <paramref name="action"/> on the UI thread and waits until it ends. Do not call it while
    /// you hold a lock that the UI thread can wait for: use <see cref="RunOrPost"/>.
    /// </summary>
    public abstract void Invoke(Action action);

    /// <summary>
    /// Runs <paramref name="action"/> now on the UI thread. From another thread it queues the action,
    /// and the task ends when the action has run.
    /// </summary>
    public abstract Task InvokeAsync(Action action, DispatcherPriority priority = default);

    /// <summary>
    /// Runs <paramref name="action"/> now on the UI thread, and queues it from any other thread.
    /// Never waits, and never throws because the dispatcher is shutting down: the update is dropped
    /// then, as nothing is left to show it, and an exception would end a device callback.
    /// </summary>
    public void RunOrPost(Action action)
    {
        if (IsCurrent)
        {
            action();
            return;
        }

        try
        {
            Post(action);
        }
        catch (Exception)
        {
            // The dispatcher is gone or is shutting down.
        }
    }

    private sealed class AppUiThread : UiThread
    {
        // Not App.IsStarted: only the desktop sets it, and the phone has a UI thread too.
        private static bool HasApplication => Application.Current is not null;

        public override bool IsCurrent => !HasApplication || Dispatcher.UIThread.CheckAccess();

        public override void Post(Action action, DispatcherPriority priority = default) =>
            Dispatcher.UIThread.Post(action, priority);

        public override void Invoke(Action action)
        {
            if (!HasApplication)
            {
                action();
                return;
            }

            Dispatcher.UIThread.Invoke(action);
        }

        public override Task InvokeAsync(Action action, DispatcherPriority priority = default)
        {
            if (IsCurrent)
            {
                action();
                return Task.CompletedTask;
            }

            return Dispatcher.UIThread.InvokeAsync(action, priority).GetTask();
        }
    }
}
