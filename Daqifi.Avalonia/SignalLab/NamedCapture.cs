using System.Globalization;
using Avalonia.Media;

namespace Daqifi.SignalLab;

/// <summary>A signal as the user saw it when the capture was taken.</summary>
/// <param name="Color">The colour of its line, as <c>#AARRGGBB</c>.</param>
/// <param name="Unit">The unit of its values, or an empty text.</param>
public sealed record CaptureSignal(SignalKey Key, string Name, string Color, string Unit);

/// <summary>
/// A capture with the names, the colours and the units of its signals. That is all that a file needs: the
/// channels can be off, or have other names, when the user opens it again.
/// </summary>
/// <param name="Signals">The signals in the order of the traces.</param>
public sealed record NamedCapture(Capture Capture, IReadOnlyList<CaptureSignal> Signals)
{
    public static NamedCapture Of(Capture capture, IReadOnlyList<LabSignal> signals) => new(capture,
        [.. capture.Traces.Select(trace => signals.FirstOrDefault(s => s.Key == trace.Signal) is { } signal
            ? new CaptureSignal(trace.Signal, signal.Name, ColorOf(signal.Color), signal.Unit)
            : new CaptureSignal(trace.Signal, trace.Signal.Name, ColorOf(null), string.Empty))]);

    /// <summary>When the trigger was, in the time of the samples.</summary>
    public DateTime Time => new(Capture.TriggerTicks);

    /// <summary>The start of a file name: <c>AI0 2026-12-24_09-30-15</c>.</summary>
    public string FileName => $"{Signals[0].Name} {Time.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture)}";

    private static string ColorOf(IBrush? brush) => (brush is ISolidColorBrush { Color: var color } ? color : Colors.LightGray).ToString();
}
