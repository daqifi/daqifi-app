using Daqifi.SignalLab.Analysis;

namespace Daqifi.SignalLab;

/// <summary>The recording that the plot shows under the open one, for the lab.</summary>
/// <param name="Name">What the user calls it.</param>
/// <param name="Signals">The signal of this recording for each signal of the open one that it has too.</param>
/// <param name="FirstTicks">Its time that is at 0 on the axis of the plot, where the user can have moved it.</param>
public sealed record ComparedPart(IRecording Recording, string Name, IReadOnlyDictionary<SignalKey, SignalKey> Signals, long FirstTicks);
