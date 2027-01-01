using System.Globalization;

namespace Daqifi.SignalLab;

/// <summary>Writes a capture as a table: the time from the trigger, and one column for each signal.</summary>
public static class CaptureCsv
{
    public static void Write(TextWriter writer, NamedCapture named, char delimiter)
    {
        var traces = named.Capture.Traces;
        writer.Write(named.Capture.IsTriggered ? "Time from trigger (s)" : "Time (s)");
        foreach (var signal in named.Signals)
        {
            writer.Write(delimiter);
            writer.Write(Header(signal.Unit.Length > 0 ? $"{signal.Name} ({signal.Unit})" : signal.Name, delimiter));
        }

        writer.Write("\r\n");
        // One frame has the same time in each trace. A signal that has no sample then leaves its place empty.
        var next = new int[traces.Count];
        while (true)
        {
            var time = double.PositiveInfinity;
            for (var i = 0; i < next.Length; i++)
            {
                if (next[i] < traces[i].Seconds.Length) { time = Math.Min(time, traces[i].Seconds[next[i]]); }
            }

            if (double.IsPositiveInfinity(time)) { return; }
            // The clock of the device counts in 100 ns.
            writer.Write(time.ToString("0.0########", CultureInfo.InvariantCulture));
            for (var i = 0; i < next.Length; i++)
            {
                writer.Write(delimiter);
                if (next[i] >= traces[i].Seconds.Length || traces[i].Seconds[next[i]] != time) { continue; }
                var value = traces[i].Values[next[i]++];
                if (double.IsFinite(value)) { writer.Write(value.ToString(CultureInfo.InvariantCulture)); }
            }

            writer.Write("\r\n");
        }
    }

    /// <summary>A spreadsheet runs a text that starts like a formula, and a channel can have any name.</summary>
    internal static string Header(string text, char delimiter)
    {
        if (text.TrimStart() is ['=' or '+' or '-' or '@', ..]) { text = "'" + text; }
        return text.AsSpan().ContainsAny([delimiter, '"', '\r', '\n']) ? $"\"{text.Replace("\"", "\"\"")}\"" : text;
    }
}
