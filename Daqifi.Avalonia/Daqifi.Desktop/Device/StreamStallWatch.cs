using System.Globalization;

namespace Daqifi.Desktop.Device;

/// <summary>
/// Finds a device that stopped sending stream frames while its connection stays open (#1152), and
/// holds the rule both shells use to warn about it.
/// </summary>
/// <remarks>
/// <para>
/// The board's WiFi can go mute in the middle of a stream: the TCP connection stays open and no
/// frame arrives. Core raises no event for this (its console keep-alive does not run while the
/// device streams), so the device stays connected and the recording looks healthy. The desktop
/// showed nothing for 74 s in a real session.
/// </para>
/// <para>
/// The watch reads each device's <see cref="IStreamingDevice.ReceivedStreamFrameCount"/> on each
/// poll. The count is a cursor: when it changed since the last poll, the device sent data. Nothing
/// is added to the receive thread, and a scale expression that drops every sample does not hide
/// data that arrived, because the count is of frames, not of published samples.
/// </para>
/// <para>
/// A device is judged only after it sent its first frame under this watch. Before that, the stream
/// is still starting, and the Live Graph's STARTING STREAM state (#860) speaks for it. That state goes
/// when one device sends data, so <see cref="WithoutFirstFrame"/> gives the devices that did not (#1108).
/// </para>
/// <para>
/// When no poll ran for <see cref="PauseGap"/>, the app was not running (a computer that slept, for
/// example), and silence is measured again from that poll. Only silence while the app ran counts,
/// as for the phone's watchdog (#981).
/// </para>
/// <para>
/// Call <see cref="Poll"/> from one thread (the UI thread).
/// </para>
/// </remarks>
// Downstream-only: no upstream counterpart.
internal sealed class StreamStallWatch
{
    /// <summary>The shortest silence that shows the warning, whatever the rate.</summary>
    public static readonly TimeSpan MinimumWarnAfter = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The number of sample periods of silence that shows the warning at a slow rate. At 1 Hz that
    /// is 20 s, so a normal gap between two samples never shows it.
    /// </summary>
    public const int WarnAfterSamplePeriods = 20;

    /// <summary>The shortest silence after which the desktop treats the connection as lost.</summary>
    public static readonly TimeSpan MinimumLostAfter = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long the polls must stop for the watch to treat the time as a pause of the app, not as
    /// silence. Several 1 s polls, and shorter than <see cref="MinimumWarnAfter"/>.
    /// </summary>
    public static readonly TimeSpan PauseGap = TimeSpan.FromSeconds(4);

    private readonly TimeProvider _clock;
    private readonly Dictionary<IStreamingDevice, Watched> _devices = new(ReferenceEqualityComparer.Instance);
    private long _lastPollAt;
    private bool _anyDeviceSentFrame;

    /// <summary>
    /// Starts a watch for a stream that is starting, and records the frame count of each of
    /// <paramref name="devices"/> now.
    /// </summary>
    /// <remarks>
    /// Make it before the devices are told to start (review of PR #1162). The first poll comes a
    /// second later, and a device can send a burst of frames in that second and then go mute. With
    /// the count recorded here, the first poll sees that burst as data. A count left from an
    /// earlier stream is in the recorded value, so it does not count as data of this stream.
    /// </remarks>
    /// <param name="clock">The clock silence is measured on.</param>
    /// <param name="devices">The connected devices.</param>
    public StreamStallWatch(TimeProvider clock, IEnumerable<IStreamingDevice> devices)
    {
        _clock = clock;
        _lastPollAt = clock.GetTimestamp();
        foreach (var device in devices)
        {
            _devices[device] = new Watched(device.ReceivedStreamFrameCount, _lastPollAt, HasSentFrame: false);
        }
    }

    /// <summary>
    /// How long a device streaming at <paramref name="rateHz"/> may send nothing before the app
    /// shows the warning: <see cref="MinimumWarnAfter"/> or <see cref="WarnAfterSamplePeriods"/>
    /// sample periods, whichever is longer.
    /// </summary>
    public static TimeSpan WarnAfter(int rateHz) =>
        rateHz <= 0
            ? MinimumWarnAfter
            : TimeSpan.FromTicks(Math.Max(MinimumWarnAfter.Ticks, WarnAfterSamplePeriods * TimeSpan.TicksPerSecond / rateHz));

    /// <summary>
    /// How long a device streaming at <paramref name="rateHz"/> may send nothing before the desktop
    /// treats its connection as lost: <see cref="MinimumLostAfter"/> or two warning times, whichever
    /// is longer.
    /// </summary>
    public static TimeSpan LostAfter(int rateHz) =>
        TimeSpan.FromTicks(Math.Max(MinimumLostAfter.Ticks, 2 * WarnAfter(rateHz).Ticks));

    /// <summary>The warning text, for example "No data from Nq1 E898 for 8 s. Check the WiFi connection."</summary>
    /// <param name="deviceLabel">The name of the device.</param>
    /// <param name="connectionType">Its link, for what to check.</param>
    /// <param name="silentFor">How long no data came.</param>
    /// <param name="taken">From <see cref="TakenStreamCheck"/>: the link is good, and another program has the stream.</param>
    public static string Describe(string deviceLabel, ConnectionType connectionType, TimeSpan silentFor, bool taken = false) =>
        $"No data from {deviceLabel} for {Seconds(silentFor)} s. {(taken ? TakenNextStep : NextStep(connectionType) + OrTaken(connectionType))}";

    /// <summary>
    /// The warning without the device name, for example "No data for 8 s. Check the WiFi
    /// connection.", for the phone, which shows its one device above the plot. A long device name
    /// made the phone's warning a third line, and the plot got shorter (review of PR #1191).
    /// </summary>
    public static string DescribeOnlyDevice(ConnectionType connectionType, TimeSpan silentFor) =>
        $"No data for {Seconds(silentFor)} s. {NextStep(connectionType)}";

    /// <summary>
    /// The warning for a device that sent nothing while another device sends data, for example
    /// "Waiting for the first data from Nq1 E898. Check the WiFi connection."
    /// </summary>
    public static string DescribeNoFirstFrame(string deviceLabel, ConnectionType connectionType) =>
        $"Waiting for the first data from {deviceLabel}. {NextStep(connectionType)}";

    /// <summary>
    /// The warning for a board that was lost in this run and is connected again. The app does not start its stream by
    /// itself, and the run goes on with the other devices, so its curves would stay empty without a word.
    /// </summary>
    public static string DescribeBack(string deviceLabel) =>
        $"{deviceLabel} is connected again, but it sends no data in this run. To get its data, press STOP and then START.";

    /// <summary>First there: a STOP here ends the stream of the other program too.</summary>
    private const string TakenNextStep =
        "Another program took the stream of the device. Stop it in that program, then press STOP and START here.";

    /// <summary>
    /// The other usual cause over USB (#1645). The app asks the board about it only at <see cref="LostAfter"/>.
    /// </summary>
    private static string OrTaken(ConnectionType connectionType) =>
        connectionType == ConnectionType.Usb ? " If another program uses the device, stop it there." : "";

    private static string Seconds(TimeSpan silentFor) =>
        ((int)silentFor.TotalSeconds).ToString(CultureInfo.CurrentCulture);

    private static string NextStep(ConnectionType connectionType) =>
        connectionType == ConnectionType.Wifi ? "Check the WiFi connection." : "Check the USB cable.";

    /// <summary>
    /// True when a device sent a frame between the last two calls of <see cref="Poll"/>. A silence of
    /// zero does not say that: a pause of the polls resets the silence, and no frame came.
    /// </summary>
    public bool FrameCame { get; private set; }

    /// <summary>
    /// Reads the frame count of each device in <paramref name="streaming"/> and reports how long
    /// each device that has sent a frame has been silent. A device that is not in the list any more
    /// is forgotten, so it is judged again from its next frame when it comes back.
    /// </summary>
    /// <param name="streaming">The devices that must send frames now.</param>
    /// <returns>Each judged device and how long since its last frame (zero when one came now).</returns>
    public IReadOnlyList<(IStreamingDevice Device, TimeSpan SilentFor)> Poll(IEnumerable<IStreamingDevice> streaming)
    {
        var now = _clock.GetTimestamp();
        var paused = _clock.GetElapsedTime(_lastPollAt, now) >= PauseGap;
        _lastPollAt = now;
        var firstFrameWasBefore = _anyDeviceSentFrame;
        FrameCame = false;

        var seen = new HashSet<IStreamingDevice>(ReferenceEqualityComparer.Instance);
        var judged = new List<(IStreamingDevice, TimeSpan)>();
        foreach (var device in streaming)
        {
            if (!seen.Add(device))
            {
                continue;
            }

            var count = device.ReceivedStreamFrameCount;
            if (!_devices.TryGetValue(device, out var watched))
            {
                _devices[device] = new Watched(count, now, HasSentFrame: false);
                continue;
            }

            if (count != watched.FrameCount)
            {
                watched = new Watched(count, now, HasSentFrame: true);
                _anyDeviceSentFrame = true;
                FrameCame = true;
            }
            else if (paused || (!watched.HasSentFrame && !firstFrameWasBefore))
            {
                watched = watched with { HeardAt = now };
            }

            _devices[device] = watched;
            if (watched.HasSentFrame)
            {
                judged.Add((device, _clock.GetElapsedTime(watched.HeardAt, now)));
            }
        }

        // Not for a device that has not sent a frame: one recorded at the start can join the list
        // after the first poll (its first input comes on later), and its burst must still count.
        foreach (var gone in _devices.Where(pair => pair.Value.HasSentFrame && !seen.Contains(pair.Key))
                     .Select(pair => pair.Key).ToList())
        {
            _devices.Remove(gone);
        }

        // One that is not in the list has nothing to send, so its wait starts when it joins.
        foreach (var idle in _devices.Where(pair => !seen.Contains(pair.Key)).Select(pair => pair.Key).ToList())
        {
            _devices[idle] = _devices[idle] with { HeardAt = now };
        }

        return judged;
    }

    /// <summary>
    /// The devices that sent no frame, and how long each has been silent at the last
    /// <see cref="Poll"/> while another device sent data. The time counts from the poll that saw the
    /// first frame of the stream, so it is zero for all of them while no device sends.
    /// </summary>
    public IEnumerable<(IStreamingDevice Device, TimeSpan SilentFor)> WithoutFirstFrame() =>
        _devices.Where(pair => !pair.Value.HasSentFrame)
            .Select(pair => (pair.Key, _clock.GetElapsedTime(pair.Value.HeardAt, _lastPollAt)));

    /// <summary>A device's frame count at the last poll, and when it last changed.</summary>
    private readonly record struct Watched(long FrameCount, long HeardAt, bool HasSentFrame);
}
