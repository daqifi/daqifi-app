using System.Collections.Concurrent;
using Avalonia.Threading;
using Daqifi.Desktop.Helpers;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// A UI thread for one test. No thread is the UI thread, except while it runs an action given here,
/// and the thread of the test with <see cref="IsThisThread"/>. <see cref="Invoke"/> and
/// <see cref="InvokeAsync"/> run the action at once, one at a time, and <see cref="Post"/> keeps it
/// until <see cref="RunPosted"/>.
/// </summary>
internal sealed class TestUiThread : UiThread
{
    private readonly ThreadLocal<bool> _isCurrent = new();
    private readonly ConcurrentQueue<Action> _posted = new();
    private readonly ConcurrentQueue<Action> _postedInBackground = new();
    private readonly Lock _oneAtATime = new();

    /// <summary>Makes the thread that creates this object the UI thread, as in a test of a click.</summary>
    public bool IsThisThread { init => _isCurrent.Value = value; }

    /// <summary>Gets each posted action, for a test that pumps its own queue.</summary>
    public Action<Action>? PostTo { get; init; }

    /// <summary>Runs before each <see cref="Invoke"/>, as work that was in the queue first.</summary>
    public Action? BeforeInvoke { get; set; }

    public override bool IsCurrent => _isCurrent.Value;

    /// <summary>The posted actions that wait, without those of <see cref="DispatcherPriority.Background"/>.</summary>
    public int PostedCount => _posted.Count;

    /// <summary>The posted actions of <see cref="DispatcherPriority.Background"/> that wait.</summary>
    public int PostedInBackgroundCount => _postedInBackground.Count;

    public override void Post(Action action, DispatcherPriority priority = default)
    {
        if (PostTo is not null) { PostTo(action); }
        else if (priority == DispatcherPriority.Background) { _postedInBackground.Enqueue(action); }
        else { _posted.Enqueue(action); }
    }

    public override void Invoke(Action action)
    {
        BeforeInvoke?.Invoke();
        lock (_oneAtATime)
        {
            var before = _isCurrent.Value;
            _isCurrent.Value = true;
            try { action(); }
            finally { _isCurrent.Value = before; }
        }
    }

    public override Task InvokeAsync(Action action, DispatcherPriority priority = default)
    {
        Invoke(action);
        return Task.CompletedTask;
    }

    public void RunPosted()
    {
        while (_posted.TryDequeue(out var action) || _postedInBackground.TryDequeue(out action)) { Invoke(action); }
    }
}

internal static class TestUiThreadExtensions
{
    /// <summary>Reads a value on the UI thread, so that no UI work changes it during the read.</summary>
    public static T Read<T>(this UiThread ui, Func<T> value)
    {
        T result = default!;
        ui.Invoke(() => result = value());
        return result;
    }
}
