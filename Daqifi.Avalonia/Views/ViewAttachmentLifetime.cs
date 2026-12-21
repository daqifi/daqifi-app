using System;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// Keeps a view's view model and its poller in step with the view's place in the visual tree
/// (#763): on detach, stop polling and dispose the view model; on the next attach, build a new
/// view model, bind it, and poll again.
/// </summary>
/// <remarks>
/// <para>
/// On Android the app builds its main view once per process, and Avalonia attaches that same view
/// to each new activity. Back on the main screen destroys the activity but not the process, so the
/// view is detached and later attached again. Before #763 the stream view only had the detach
/// half: it stopped its timer and disposed its view model, and nothing undid that on the next
/// attach. The new activity then showed a view whose disposed view model could still connect and
/// stream, but no timer polled it, so the Live Graph stayed at zero samples and the silent-stream
/// watchdog never ran.
/// </para>
/// <para>
/// A view model is made new rather than reused because <c>Dispose</c> is the release path: it
/// stops the stream, releases the device and drops its static subscriptions. A fresh instance is
/// the only state that is known to be whole.
/// </para>
/// <para>
/// Plain delegates, not Avalonia types, so that the test project, which runs no Avalonia
/// dispatcher, can drive the whole contract.
/// </para>
/// </remarks>
internal sealed class ViewAttachmentLifetime<TViewModel> where TViewModel : class, IDisposable
{
    private readonly Func<TViewModel> _create;
    private readonly Action<TViewModel> _bind;
    private readonly Action _startPolling;
    private readonly Action _stopPolling;
    private readonly Action<TViewModel, TViewModel>? _replaced;
    private bool _released;

    /// <summary>
    /// Builds and binds the first view model. Polling starts on <see cref="Attached"/>, not here:
    /// a view that is built and never shown has nothing to poll. <paramref name="replaced"/> gets the
    /// disposed view model and its bound replacement, so the new one can show what the old one ended
    /// (#1015).
    /// </summary>
    public ViewAttachmentLifetime(
        Func<TViewModel> create, Action<TViewModel> bind, Action startPolling, Action stopPolling,
        Action<TViewModel, TViewModel>? replaced = null)
    {
        _create = create;
        _bind = bind;
        _startPolling = startPolling;
        _stopPolling = stopPolling;
        _replaced = replaced;
        Current = create();
        bind(Current);
    }

    /// <summary>The view model the view is bound to now.</summary>
    public TViewModel Current { get; private set; }

    /// <summary>
    /// The view went on screen. After a detach, replaces the disposed view model with a new,
    /// bound one. Then starts polling.
    /// </summary>
    public void Attached()
    {
        if (_released)
        {
            var previous = Current;
            Current = _create();
            _bind(Current);
            _released = false;
            _replaced?.Invoke(previous, Current);
        }
        _startPolling();
    }

    /// <summary>
    /// The view left the visual tree, for example because Android destroyed the activity. Stops
    /// polling, then disposes the view model, which stops a running stream and releases the device.
    /// A second detach without an attach between them does not dispose twice.
    /// </summary>
    /// <param name="keep">
    /// The next attach follows at once, because Android makes the activity again for a configuration
    /// change (#1282). Only the polling stops: the view model keeps its stream, recording and device.
    /// </param>
    public void Detached(bool keep = false)
    {
        _stopPolling();
        if (keep || _released) { return; }
        _released = true;
        Current.Dispose();
    }
}
