using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.Device;

/// <summary>
/// The log lines of the frames that one device sends in debug mode: one line for each second, not one
/// for each frame. At 1000 Hz a line for each frame pushed all older lines out of the log in minutes,
/// and support asks for the debug mode to get that log (#1449).
/// </summary>
/// <remarks>
/// There is no timer: the next frame or <see cref="Flush"/> writes the line. Frames come on the thread
/// that reads the stream, and <see cref="Flush"/> from any thread. No line is written under the lock.
/// </remarks>
internal sealed class DebugFrameLog(IAppLogger logger, TimeProvider clock)
{
    private static readonly TimeSpan LineInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// A frame this long after the one before gets its line at once, by the time it came or by the
    /// device clock: a frame that came late makes the time to the next one short. Less than
    /// <see cref="LineInterval"/>, so each frame of a 1 Hz stream has a line, also when it is early.
    /// </summary>
    private static readonly TimeSpan SlowFrame = TimeSpan.FromSeconds(0.9);

    /// <summary>
    /// How many lines more than one for each second a stream can have because of the device clock. A
    /// clock that jumps with each frame must not bring the line for each frame back.
    /// </summary>
    private const int ExtraLines = 10;

    private readonly Lock _gate = new();

    // The newest frame and when it came. No frame: the next one is the first of the stream.
    private DebugDataModel? _last;
    private long _lastAt;

    // Since the last line.
    private long _lineAt;
    private int _frames;
    private TimeSpan _largestDeviceDistance;
    private TimeSpan _largestArrivalDistance;

    // Since the first frame of the stream.
    private long _firstAt;
    private long _lines;
    private long _layoutChanges;

    /// <summary>Counts <paramref name="frame"/>, and writes a line when one is due.</summary>
    public void Add(DebugDataModel frame)
    {
        string line;
        lock (_gate)
        {
            var now = clock.GetTimestamp();
            _frames++;
            if (!IsLineDue(frame, now)) { return; }
            line = TakeLine(now);
        }

        logger.Information(line);
    }

    /// <summary>
    /// Writes the line of the frames that have none yet. The next frame is then the first of a stream.
    /// Call it when the stream ends, also after it ended.
    /// </summary>
    public void Flush()
    {
        string? line;
        lock (_gate)
        {
            line = _frames > 0 ? TakeLine(clock.GetTimestamp()) : null;
            _last = null;
            _lines = 0;
            _layoutChanges = 0;
        }

        if (line != null) { logger.Information(line); }
    }

    /// <summary>Makes <paramref name="frame"/> the newest one, and says whether it must be written now.</summary>
    [MemberNotNull(nameof(_last))]
    private bool IsLineDue(DebugDataModel frame, long now)
    {
        var (before, beforeAt) = (_last, _lastAt);
        (_last, _lastAt) = (frame, now);
        if (before is null)
        {
            _firstAt = _lineAt = now;
            return true;
        }

        var arrivalDistance = clock.GetElapsedTime(beforeAt, now);
        var deviceDistance = frame.Timestamp - before.Timestamp;
        if (arrivalDistance > _largestArrivalDistance) { _largestArrivalDistance = arrivalDistance; }
        if (deviceDistance > _largestDeviceDistance) { _largestDeviceDistance = deviceDistance; }

        // Throttled as the other reports of a frame are: a device that changes its layout with each
        // frame must not bring the line for each frame back.
        var isUnusual = (frame.AnalogDataCount, frame.ChannelEnableMask) != (before.AnalogDataCount, before.ChannelEnableMask)
                        && AbstractStreamingDevice.IsReportedDiscardOccurrence(++_layoutChanges);

        var isSlow = arrivalDistance >= SlowFrame ||
                     (deviceDistance >= SlowFrame && _lines < clock.GetElapsedTime(_firstAt, now).TotalSeconds + ExtraLines);

        return isUnusual || isSlow || clock.GetElapsedTime(_lineAt, now) >= LineInterval;
    }

    /// <summary>The line of the frames since the last line, with the values of the newest one.</summary>
    private string TakeLine(long now)
    {
        // One frame has the line that each frame had before: a stream of 1 Hz or less keeps its lines.
        var line = _last!.LogSummary;
        if (_frames > 1)
        {
            line += string.Create(CultureInfo.InvariantCulture,
                $" | Frames:{_frames} in {clock.GetElapsedTime(_lineAt, now).TotalSeconds:F3} s" +
                $" | Largest distance between frames: {_largestDeviceDistance.TotalMilliseconds:F1} ms by the device clock," +
                $" {_largestArrivalDistance.TotalMilliseconds:F1} ms at arrival");
        }

        if (_layoutChanges > 0)
        {
            line += string.Create(CultureInfo.InvariantCulture, $" | Changes of the channels or the number of values: {_layoutChanges}");
        }

        _lineAt = now;
        _lines++;
        _frames = 0;
        _largestDeviceDistance = _largestArrivalDistance = TimeSpan.Zero;
        return line;
    }
}
