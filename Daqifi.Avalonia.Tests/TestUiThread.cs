using System.Collections.Concurrent;
using Avalonia.Threading;
using Daqifi.Desktop.Helpers;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// A UI thread for one test. No thread is the UI thread, except while it runs an action given here.
/// <see cref="Invoke"/> and <see cref="InvokeAsync"/> run the action at once, and <see cref="Post"/> keeps it until
/// <see cref="RunPosted"/>.
/// </summary>
internal sealed class TestUiThread : UiThread
{
    private readonly ThreadLocal<bool> _isCurrent = new();
    private readonly ConcurrentQueue<Action> _posted = new();

    public override bool IsCurrent => _isCurrent.Value;

    public int PostedCount => _posted.Count;

    public override void Post(Action action) => _posted.Enqueue(action);

    public override void Invoke(Action action)
    {
        var before = _isCurrent.Value;
        _isCurrent.Value = true;
        try { action(); }
        finally { _isCurrent.Value = before; }
    }

    public override Task InvokeAsync(Action action, DispatcherPriority priority = default)
    {
        Invoke(action);
        return Task.CompletedTask;
    }

    public void RunPosted()
    {
        while (_posted.TryDequeue(out var action)) { Invoke(action); }
    }
}
