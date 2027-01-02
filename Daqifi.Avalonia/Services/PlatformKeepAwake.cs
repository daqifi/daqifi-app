namespace Daqifi.Avalonia.Services;

/// <summary>
/// Static registration point: a platform head sets <see cref="Current"/> at startup to keep its
/// device awake while a DAQiFi device streams or the app reads or writes data. The iOS head does, and the desktop head on Linux.
/// Windows and macOS need no registration, and on Android the foreground service keeps a stream alive
/// with the screen off.
/// </summary>
public static class PlatformKeepAwake
{
    /// <summary>
    /// Called with <c>true</c> when the first stream or operation starts and with <c>false</c> when the
    /// last one ends, in that order and never on the UI thread.
    /// </summary>
    public static Action<bool>? Current { get; set; }
}
