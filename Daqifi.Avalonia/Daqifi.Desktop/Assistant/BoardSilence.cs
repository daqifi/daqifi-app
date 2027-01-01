using Daqifi.Desktop.Device;

namespace Daqifi.Desktop.Assistant;

/// <summary>
/// Finds a board that stopped to send during a test. The app calls such a board connected for some time: after the power of
/// a USB port went, about 16 seconds.
/// </summary>
/// <param name="mustSend">The boards with an input or an output in the test.</param>
internal sealed class BoardSilence(IEnumerable<IStreamingDevice> mustSend, TimeProvider time)
{
    /// <summary>More than the pauses that a good WiFi link has, and five samples at the lowest rate. Alarms use the same.</summary>
    internal static readonly TimeSpan Limit = SignalLab.AlarmOutputs.Silence;

    private sealed class Watched(IStreamingDevice board, long at)
    {
        public IStreamingDevice Board { get; } = board;
        public long Frames { get; set; } = board.ReceivedStreamFrameCount;
        public long At { get; set; } = at;
    }

    private readonly List<Watched> _boards = [.. mustSend.Distinct().Select(b => new Watched(b, time.GetTimestamp()))];

    /// <summary>A board that sent nothing for <see cref="Limit"/>, or null. Call it often.</summary>
    public IStreamingDevice? Find()
    {
        foreach (var watched in _boards)
        {
            if (watched.Board.ReceivedStreamFrameCount is var frames && frames != watched.Frames) { (watched.Frames, watched.At) = (frames, time.GetTimestamp()); }
        }

        return _boards.Find(b => time.GetElapsedTime(b.At) >= Limit)?.Board;
    }

    /// <summary>If a board sent nothing for a second, or for two sample periods: the end of its part is missing.</summary>
    public bool IsLate()
    {
        _ = Find();
        return _boards.Exists(b => time.GetElapsedTime(b.At).TotalSeconds > Math.Max(1, 2.0 / Math.Max(1, b.Board.RunningStreamingFrequency)));
    }

    /// <summary>If each board sent something after this moment.</summary>
    public Func<bool> SentSinceNow()
    {
        var now = _boards.Select(b => b.Board.ReceivedStreamFrameCount).ToList();
        return () => _boards.Zip(now).All(b => b.First.Board.ReceivedStreamFrameCount != b.Second);
    }
}
