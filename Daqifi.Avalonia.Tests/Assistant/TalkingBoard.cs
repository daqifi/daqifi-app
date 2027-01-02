using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;

namespace Daqifi.Avalonia.Tests.Assistant;

/// <summary>A board that says which levels its outputs have, until its link is dead. The app still calls it connected then.</summary>
internal sealed class TalkingBoard(int digitalChannels = 1) : CoreBackedBenchDevice(analogInputs: 1, digitalChannels)
{
    private uint _high;
    private long _frames;

    public bool IsDead { get; set; }

    /// <summary>It says the levels in its stream. If not, it answers a question.</summary>
    public bool IsInStream { get; set; }

    /// <summary>No stream data comes. The board can still answer.</summary>
    public bool IsSilent { get; set; }

    /// <summary>How long the frames that come now were held back.</summary>
    public TimeSpan Late { get; set; }

    public override bool IsStreamSilent => IsSilent;

    private uint High()
    {
        // What came before the link went. A later command is lost.
        if (!IsDead) { _high = DataChannels.Where(c => c.IsOutput && c.IsDigitalOn).Aggregate(0u, (bits, c) => bits | 1u << c.Index); }
        return _high;
    }

    /// <summary>The board takes the commands that were sent until now.</summary>
    public void Take() => High();

    public override BoardLevels? StreamedLevels => !IsInStream ? null : new BoardLevels(High(), IsDead ? _frames : ++_frames, Late);

    public override Task<bool?> AskForLevelAsync(DigitalChannel pin) =>
        Task.FromResult<bool?>(IsInStream || IsDead ? null : new BoardLevels(High(), 0).IsHigh(pin.Index));
}
