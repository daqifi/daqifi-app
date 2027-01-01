namespace Daqifi.Avalonia.Services;

/// <summary>What the phone does with its device, for the status outside the app (#1018).</summary>
public enum BackgroundActivityKind
{
    /// <summary>No device is connected.</summary>
    None,
    Connected,
    Streaming,
    Recording,
    LoggingToDevice,
}

/// <summary>
/// The state the Android notification shows while the app is not on screen (#1018): what the phone
/// does, with which device, and since when.
/// </summary>
/// <remarks>
/// The notification said only "Connected to 1 device", also during a recording, because the
/// Android head knew only the connection count. The mobile shell owns the stream and recording
/// state, so it publishes this record through <see cref="BackgroundActivityStatus"/>, and the head
/// shows it. A value record: an unchanged state compares equal, so it causes no update.
/// </remarks>
/// <param name="Kind">What the phone does.</param>
/// <param name="DeviceName">The device's short label, as the device bar shows it, or "2 devices".</param>
/// <param name="ChannelCount">The channels of the run; 0 when nothing runs.</param>
/// <param name="RateHz">The rate of the run; 0 when nothing runs, or when its devices have different rates.</param>
/// <param name="Since">When <paramref name="Kind"/> started. The notification counts from it.</param>
/// <param name="RunId">
/// Unique in the process for each change of <paramref name="Kind"/>. A Stop from the notification
/// carries it, so a late Stop from an earlier run cannot end a later one (review of PR #1025).
/// </param>
public sealed record BackgroundActivity(
    BackgroundActivityKind Kind,
    string DeviceName,
    int ChannelCount,
    int RateHz,
    DateTimeOffset Since,
    long RunId)
{
    public static readonly BackgroundActivity None =
        new(BackgroundActivityKind.None, "", 0, 0, DateTimeOffset.MinValue, 0);

    private static long _lastRunId;

    /// <summary>A new <see cref="RunId"/>, never used before in this process.</summary>
    public static long NextRunId() => Interlocked.Increment(ref _lastRunId);

    /// <summary>True while a run is on: the notification shows a timer and a Stop action then.</summary>
    public bool IsRunning => Kind is BackgroundActivityKind.Streaming
        or BackgroundActivityKind.Recording
        or BackgroundActivityKind.LoggingToDevice;

    // A wait and its recording share the same RunId, so Stop remains valid across the first sample.
    public bool WaitingForFirstSample { get; init; }

    /// <summary>
    /// True when REC started the recording during a stream (#1144). Stop in the notification stops
    /// the stream, as the app's stream button does, so it then says "Stop streaming", as that
    /// button does. Only REC in the app ends the recording and keeps the stream.
    /// </summary>
    public bool RecordingStartedDuringStream { get; init; }

    private string Device => string.IsNullOrWhiteSpace(DeviceName) ? "the device" : DeviceName;

    /// <summary>The first line: what the phone does, and with which device.</summary>
    public string Title => Kind switch
    {
        BackgroundActivityKind.Connected => $"Connected to {Device}",
        BackgroundActivityKind.Streaming => $"Streaming from {Device}",
        BackgroundActivityKind.Recording when WaitingForFirstSample => "Waiting for the first sample…",
        BackgroundActivityKind.Recording => $"Recording from {Device}",
        BackgroundActivityKind.LoggingToDevice => $"Logging to the SD card on {Device}",
        _ => "DAQiFi",
    };

    /// <summary>The second line: the run's channels and rate, and where a recording goes.</summary>
    public string Text => Kind switch
    {
        BackgroundActivityKind.Connected => "Not streaming. Tap to open DAQiFi.",
        BackgroundActivityKind.Recording when WaitingForFirstSample => $"{Device} · {Run}",
        BackgroundActivityKind.Recording => $"{Run} · saved in this app",
        BackgroundActivityKind.Streaming or BackgroundActivityKind.LoggingToDevice => Run,
        _ => "",
    };

    /// <summary>The label of the Stop action; empty when nothing runs.</summary>
    public string StopLabel => Kind switch
    {
        BackgroundActivityKind.Streaming => "Stop streaming",
        BackgroundActivityKind.Recording => RecordingStartedDuringStream ? "Stop streaming" : "Stop recording",
        BackgroundActivityKind.LoggingToDevice => "Stop logging",
        _ => "",
    };

    private string Run =>
        $"{(ChannelCount == 1 ? "1 channel" : $"{ChannelCount} channels")}" + (RateHz > 0 ? $" at {RateHz} Hz" : "");
}

/// <summary>
/// The one place where the mobile shell publishes its <see cref="BackgroundActivity"/> and where a
/// platform head reads it. Static, as <see cref="NetworkDiscoveryScope"/> is: the shell and the
/// Android head do not know each other.
/// </summary>
public static class BackgroundActivityStatus
{
    private static readonly object Gate = new();
    private static BackgroundActivity _current = BackgroundActivity.None;

    /// <summary>The last state the shell published.</summary>
    public static BackgroundActivity Current
    {
        get { lock (Gate) { return _current; } }
    }

    /// <summary>Raised on the publishing thread when <see cref="Current"/> changes. Not for an equal state.</summary>
    public static event Action? Changed;

    /// <summary>
    /// Raised when the user taps Stop in the notification, with the <see cref="BackgroundActivity.RunId"/>
    /// the notification showed. The shell stops that run, and only that run, through the same path
    /// as its own Stop button, so a recording is saved.
    /// </summary>
    public static event Action<long>? StopRequested;

    public static void Publish(BackgroundActivity activity)
    {
        lock (Gate)
        {
            if (_current == activity) { return; }
            _current = activity;
        }

        Changed?.Invoke();
    }

    public static void RequestStop(long runId) => StopRequested?.Invoke(runId);

    /// <summary>
    /// Raised when a recording ends and the user did not stop it (#1283). Two times: at once, with
    /// <see cref="EarlyRecordingEnd.Saving"/> true, and again when the save has its result.
    /// </summary>
    public static event Action<EarlyRecordingEnd>? RecordingEndedEarly;

    public static void ReportRecordingEndedEarly(EarlyRecordingEnd end) => RecordingEndedEarly?.Invoke(end);

    private static long _latestRun;

    /// <summary>
    /// The last run (a stream, or a recording that started during one) that the shell started. For
    /// the process, not for one shell: a new shell can record while an old one still saves.
    /// </summary>
    public static long LatestRun => Interlocked.Read(ref _latestRun);

    /// <summary>The shell starts a new run, so an earlier recording's alert is out of date.</summary>
    public static void BeginRun() => Interlocked.Increment(ref _latestRun);
}

/// <summary>A recording that ended when the user did not stop it (#1283).</summary>
/// <param name="Text">Why it ended and what is saved, for the user.</param>
/// <param name="Saving">True while the save has no result yet.</param>
/// <param name="Run">The <see cref="BackgroundActivityStatus.LatestRun"/> when the recording ended.</param>
public sealed record EarlyRecordingEnd(string Text, bool Saving, long Run)
{
    /// <summary>
    /// False after the user started a new run. "Recording stopped" would then be wrong outside the
    /// app: a recording can be running. Read it when the alert goes out, not before.
    /// </summary>
    public bool IsLatestRun => Run == BackgroundActivityStatus.LatestRun;
}

/// <summary>
/// Lets a notification update go out at most once an interval (#1018). A change inside the interval
/// waits for the end of it, and only the latest state is then shown.
/// </summary>
public sealed class UpdateThrottle(TimeSpan interval)
{
    private DateTimeOffset? _lastSent;

    /// <summary>How long to wait before the next update can go out; zero when it can go out now.</summary>
    public TimeSpan DelayAt(DateTimeOffset now)
    {
        // The phone's clock can be set back. Zero then, not a wait for the clock to come back here.
        if (_lastSent is not { } last || now < last) { return TimeSpan.Zero; }
        var wait = last + interval - now;
        return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
    }

    public void MarkSent(DateTimeOffset now) => _lastSent = now;

    /// <summary>Forgets the last update, so the first update after a restart goes out at once.</summary>
    public void Reset() => _lastSent = null;
}
