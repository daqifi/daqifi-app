namespace Daqifi.SignalLab;

/// <summary>What an output gets when its alarm can no longer look at the signal.</summary>
public enum OutputAtStop
{
    Low,
    High,

    /// <summary>It stays as it is.</summary>
    Keep,
}

/// <summary>The output that an alarm switches.</summary>
/// <param name="Pin">The device, and the name of the pin that does not change when the user renames it.</param>
/// <param name="Name">The name to show while the device is not connected.</param>
/// <param name="IsHigh">The level while the signal is past the limit.</param>
/// <param name="SwitchesBack">Whether it gets the other level when the alarm ends.</param>
/// <param name="AtStop">What it gets when the stream stops or goes silent, or the alarm is turned off.</param>
public sealed record AlarmOutput(SignalKey Pin, string Name, bool IsHigh = true, bool SwitchesBack = true, OutputAtStop AtStop = OutputAtStop.Low);
