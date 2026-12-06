namespace Daqifi.Desktop.Device;

/// <summary>
/// Whether a device is starting its stream off the UI thread somewhere in the app (#887).
/// </summary>
/// <remarks>
/// <para>
/// The phone shell starts the device on the thread pool, because the device reads its capability
/// document before it starts and that read froze the app. During that time the shell has already
/// chosen the channels it plots and counts, so a channel change from another pane must wait: on the
/// device it would make the stream differ from what the shell shows. The phone's Channels pane and
/// its shell are siblings that do not know each other, so the state is process-wide, as
/// <c>MobileShellViewModel.StreamingStopped</c> is.
/// </para>
/// <para>
/// The desktop does not use it: its Channels pane already locks while
/// <c>LoggingManager.Active</c> is true, which covers its start (PR #882).
/// </para>
/// </remarks>
// Downstream-only: no upstream counterpart.
public static class StreamStartInProgress
{
    private static int _starts;

    /// <summary>True while at least one start is in progress.</summary>
    public static bool IsActive => Volatile.Read(ref _starts) > 0;

    /// <summary>
    /// Raised when <see cref="IsActive"/> may have changed, on the thread that began or ended the
    /// start. Subscribers must unsubscribe.
    /// </summary>
    public static event Action? Changed;

    /// <summary>Marks a start as in progress until the result is disposed.</summary>
    public static IDisposable Begin()
    {
        Interlocked.Increment(ref _starts);
        Changed?.Invoke();
        return new Start();
    }

    private sealed class Start : IDisposable
    {
        private int _ended;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) != 0) { return; }
            Interlocked.Decrement(ref _starts);
            Changed?.Invoke();
        }
    }
}
