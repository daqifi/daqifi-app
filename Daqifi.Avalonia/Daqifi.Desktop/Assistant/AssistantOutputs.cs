using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.Assistant;

/// <summary>
/// The outputs that the assistant switched, and the level that each one gets when nobody looks after it any more.
/// On the UI thread.
/// </summary>
internal sealed class AssistantOutputs
{
    private sealed record Held(bool Level, bool After, string Name);

    private readonly Dictionary<DigitalChannel, Held> _held = new(ReferenceEqualityComparer.Instance);

    public bool HasAny => _held.Count > 0;

    /// <summary>Gives the output a level. False when the board is not connected.</summary>
    /// <param name="name">What the person knows it by, with its board.</param>
    public bool Set(DigitalChannel output, bool isHigh, bool after, string? name = null)
    {
        _held[output] = new Held(isHigh, after, name ?? output.Name);
        return output.Drive(isHigh);
    }

    /// <summary>
    /// Gives each output its level for the end. One that the person, or an alarm, switched since then stays as it is.
    /// </summary>
    /// <returns>The outputs that the app could not reach, and that can still have the other level.</returns>
    public IReadOnlyList<string> Release(IEnumerable<DigitalChannel>? only = null)
    {
        var left = new List<string>();
        foreach (var output in (only ?? _held.Keys).ToList())
        {
            if (!_held.Remove(output, out var held) || !output.IsOutput || output.IsPwmEnabled || output.IsDigitalOn != held.Level) { continue; }
            if (!TryDrive(output, held.After) && held.After != held.Level) { left.Add($"{held.Name} ({(held.Level ? "HIGH" : "LOW")})"); }
        }

        return left;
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
