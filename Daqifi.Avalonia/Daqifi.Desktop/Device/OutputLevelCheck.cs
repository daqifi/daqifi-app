using Daqifi.Desktop.Channel;

namespace Daqifi.Desktop.Device;

/// <summary>
/// Asks the board which level an output has. A command that went out without an error says nothing: a dead link takes
/// commands, and the app still calls the board connected for some seconds.
/// </summary>
internal static class OutputLevelCheck
{
    /// <summary>The time that the command gets to reach the board, before the first look.</summary>
    internal static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);

    /// <summary>How long after the command the board must have measured a level. WiFi can hold frames back for seconds, and
    /// those from before the command say nothing about it.</summary>
    internal static readonly TimeSpan MeasuredAfter = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan Look = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Waits until the board says that <paramref name="pin"/> has this level: in its stream, or as the answer to a question
    /// when it does not stream. Call it right after the command.
    /// </summary>
    /// <returns>False when the board did not say it in <paramref name="limit"/>. Null when another command replaced this one.</returns>
    public static async Task<bool?> HasLevelAsync(DigitalChannel pin, bool isHigh, TimeSpan limit, TimeProvider time)
    {
        var start = time.GetTimestamp();
        var command = pin.OutputCommands;
        await Task.Delay(Settle, time);
        var before = pin.Owner?.StreamedLevels?.Frames;
        var looked = time.GetElapsedTime(start);
        while (true)
        {
            if (pin.OutputCommands != command || pin.IsDigitalOn != isHigh) { return null; }
            if (pin.Owner is not { IsConnected: true } board) { return false; }
            var now = time.GetElapsedTime(start);
            if (board.StreamedLevels is { } streamed && streamed.Frames != before)
            {
                // It came after the last look, so the board measured it at this time or later.
                if (looked - streamed.Late >= MeasuredAfter && streamed.IsHigh(pin.Index) == isHigh) { return true; }
                before = streamed.Frames;
            }

            looked = now;
            var left = limit - now;
            if (left <= TimeSpan.Zero) { return false; }
            try
            {
                // On a dead link the answer can take longer than the caller wants to wait.
                if (await board.AskForLevelAsync(pin).WaitAsync(left, time) == isHigh && pin.OutputCommands == command) { return true; }
            }
            catch (TimeoutException) { return false; }

            await Task.Delay(Look, time);
        }
    }
}

/// <summary>The levels at the digital pins of a board, as the board measured them. It reads an output back too.</summary>
/// <param name="High">A bit for each pin that is HIGH.</param>
/// <param name="Frames">How many frames with levels came. Only a change has a meaning.</param>
/// <param name="Late">How much longer this frame was on its way than the quickest one of the stream.</param>
public readonly record struct BoardLevels(uint High, long Frames, TimeSpan Late = default)
{
    public bool IsHigh(int pin) => pin is >= 0 and < 32 && (High >> pin & 1) != 0;
}
