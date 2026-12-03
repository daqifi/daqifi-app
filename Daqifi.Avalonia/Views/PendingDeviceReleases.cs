using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// The device closes still running, one entry for each board. A reconnect to a board waits for its
/// entry, because the Nyquist accepts one TCP client and refuses a connect while the old socket is
/// still open.
/// </summary>
/// <remarks>
/// <para>
/// One instance for the process (<see cref="Process"/>), not one for each shell. A board's single
/// slot belongs to the board, not to the view model that let go of it. Android replaces the mobile
/// shell's view model when Back destroys the activity (#763), and the close that Back starts is still
/// running when the replacement connects. A tracker inside the old view model let the new one connect
/// at once and meet a board that still held the old socket (review of PR #764).
/// </para>
/// <para>
/// An entry is removed when its close finishes. The tracker lives as long as the process, so a kept
/// entry for every board address the app ever let go of would only grow (review of PR #764).
/// </para>
/// <para>
/// Thread-safe: closes are added from the UI thread and finish on pool threads.
/// </para>
/// </remarks>
internal sealed class PendingDeviceReleases
{
    /// <summary>The one tracker every mobile shell in the process uses.</summary>
    public static PendingDeviceReleases Process { get; } = new();

    private readonly Dictionary<string, Task> _closes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The number of boards with a close still recorded. For tests.</summary>
    internal int Count
    {
        get
        {
            lock (_closes)
            {
                return _closes.Count;
            }
        }
    }

    /// <summary>
    /// Records <paramref name="close"/> for <paramref name="endpoint"/>. Two closes to one endpoint
    /// (a reconnect that outlived its wait, then let go again) must both finish before that board's
    /// slot is free. The entry is removed when the recorded task finishes.
    /// </summary>
    public void Add(string endpoint, Task close)
    {
        Task tracked;
        lock (_closes)
        {
            tracked = _closes.TryGetValue(endpoint, out var earlier) && !earlier.IsCompleted
                ? Task.WhenAll(earlier, close)
                : close;
            _closes[endpoint] = tracked;
        }

        // Outside the lock: for a close that is already done, the continuation runs inline here.
        tracked.ContinueWith(
            done => Remove(endpoint, done),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>The close still running for <paramref name="endpoint"/>, or a completed task.</summary>
    public Task For(string endpoint)
    {
        lock (_closes)
        {
            return _closes.TryGetValue(endpoint, out var task) ? task : Task.CompletedTask;
        }
    }

    /// <summary>
    /// Removes the entry for <paramref name="endpoint"/> only if it is still <paramref name="done"/>.
    /// A newer close for the same board replaces the entry, and the finish of an older close must
    /// not remove it.
    /// </summary>
    private void Remove(string endpoint, Task done)
    {
        lock (_closes)
        {
            if (_closes.TryGetValue(endpoint, out var current) && ReferenceEquals(current, done))
            {
                _closes.Remove(endpoint);
            }
        }
    }
}
