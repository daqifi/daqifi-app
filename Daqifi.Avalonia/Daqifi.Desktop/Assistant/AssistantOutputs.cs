using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;

namespace Daqifi.Desktop.Assistant;

/// <summary>
/// The outputs that the assistant switched, and the level that each one gets when nobody looks after it any more. An output
/// has a level when its board says so, not when the app sent the command. On the UI thread.
/// </summary>
/// <param name="time">The clock to wait with.</param>
/// <param name="leftOn">Tells the person about outputs that possibly did not get their level for the end.</param>
internal sealed class AssistantOutputs(Func<TimeProvider> time, Action<IReadOnlyList<string>> leftOn)
{
    /// <summary>How long a board has to say that an output has its level. Longer than the end of a stream takes, because the
    /// board answers a question only after that.</summary>
    internal static readonly TimeSpan AnswerTime = TimeSpan.FromSeconds(8);

    private sealed record Held(bool Level, bool After, string Name);

    private readonly Dictionary<DigitalChannel, Held> _held = new(ReferenceEqualityComparer.Instance);

    /// <summary>The last end of each output: the output as the person knows it when it can still have the other level, or null.</summary>
    private readonly Dictionary<DigitalChannel, Task<string?>> _ends = new(ReferenceEqualityComparer.Instance);

    public bool HasAny => _held.Count > 0;

    /// <summary>Sends the output a level. False when the board is not connected. True does not say that the output has it:
    /// <see cref="HasLevelAsync"/> does.</summary>
    /// <param name="name">What the person knows it by, with its board.</param>
    public bool Set(DigitalChannel output, bool isHigh, bool after, string? name = null)
    {
        _held[output] = new Held(isHigh, after, name ?? output.Name);
        _ends.Remove(output);
        var wasSent = output.Drive(isHigh);
        ShowIfSilent(output);
        return wasSent;
    }

    /// <summary>A board that sends nothing now possibly does not get the command either, so the app shows UNKNOWN at once.</summary>
    private static void ShowIfSilent(DigitalChannel output)
    {
        if (output.Owner is not { IsConnected: true, IsStreamSilent: false }) { output.ShowLevelOfBoard(null); }
    }

    /// <summary>
    /// If the board says that the output has the level that <see cref="Set"/> sent. Null when another command came. The app
    /// shows UNKNOWN for an output with no answer.
    /// </summary>
    public async Task<bool?> HasLevelAsync(DigitalChannel output, bool isHigh, TimeSpan limit)
    {
        var hasLevel = await OutputLevelCheck.HasLevelAsync(output, isHigh, limit, time());
        if (hasLevel is { } isConfirmed) { output.ShowLevelOfBoard(isConfirmed ? isHigh : null); }
        return hasLevel;
    }

    /// <summary>
    /// Sends each output its level for the end at once, and then waits until the boards say that they have it. One that the
    /// person, or an alarm, switched since then stays as it is.
    /// </summary>
    /// <param name="only">These outputs, also when another call ended them already. Without it, all that are held.</param>
    /// <returns>The outputs that can still have the other level. The person was told.</returns>
    public async Task<IReadOnlyList<string>> ReleaseAsync(IEnumerable<DigitalChannel>? only = null)
    {
        var pins = (only ?? _held.Keys).ToList();
        var started = new List<Task<string?>>();
        foreach (var pin in pins)
        {
            if (!_held.Remove(pin, out var held)) { continue; }
            started.Add(_ends[pin] = EndAsync(pin, held));
        }

        var all = pins.Select(p => _ends.GetValueOrDefault(p)).OfType<Task<string?>>().ToList();
        var mine = (await Task.WhenAll(started)).OfType<string>().ToList();
        if (mine.Count > 0) { leftOn(mine); }
        return [.. (await Task.WhenAll(all)).OfType<string>()];
    }

    private async Task<string?> EndAsync(DigitalChannel output, Held held)
    {
        if (!output.IsOutput || output.IsPwmEnabled || output.IsDigitalOn != held.Level) { return null; }
        var wasSent = TryDrive(output, held.After);
        ShowIfSilent(output);
        // The person wants it HIGH after the work, and it was HIGH before.
        if (held is { Level: true, After: true }) { return null; }
        // LOW after LOW is asked too: the LOW of a step can be lost as well as this one.
        return wasSent && await HasLevelAsync(output, held.After, AnswerTime) != false ? null : $"{held.Name} ({(held.After ? "LOW" : "HIGH")})";
    }

    /// <summary>One output that cannot be switched must not keep the next ones on.</summary>
    private static bool TryDrive(DigitalChannel output, bool isHigh)
    {
        try
        {
            return output.Drive(isHigh);
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, "An output that the AI assistant switched could not get its level for the end.");
            return false;
        }
    }
}
