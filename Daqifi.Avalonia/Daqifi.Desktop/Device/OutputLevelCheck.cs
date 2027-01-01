using Daqifi.Desktop.Channel;

namespace Daqifi.Desktop.Device;

/// <summary>
/// Asks the board which level an output has. A command that went out without an error says nothing: a dead link takes
/// commands, and the app still calls the board connected for some seconds.
/// </summary>
internal static class OutputLevelCheck
{
    /// <summary>Frames from before the command can still be on their way.</summary>
    internal static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);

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
        while (true)
        {
            if (pin.OutputCommands != command || pin.IsDigitalOn != isHigh) { return null; }
            if (pin.Owner is not { IsConnected: true } board) { return false; }
            if (board.StreamedLevels is { } streamed && streamed.Frames != before && streamed.IsHigh(pin.Index) == isHigh) { return true; }
            var left = limit - time.GetElapsedTime(start);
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
public readonly record struct BoardLevels(uint High, long Frames)
{
    public bool IsHigh(int pin) => pin is >= 0 and < 32 && (High >> pin & 1) != 0;
}
