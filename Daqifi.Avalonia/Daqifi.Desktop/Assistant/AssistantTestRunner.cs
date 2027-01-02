namespace Daqifi.Desktop.Assistant;

/// <summary>
/// The time of a test: when each step of the outputs comes, and when the test is over. Before each step it looks again if
/// the test may go on, because everything can change during a wait.
/// </summary>
internal static class AssistantTestRunner
{
    /// <summary>How often it looks if the test can go on.</summary>
    private static readonly TimeSpan Look = TimeSpan.FromMilliseconds(50);

    /// <summary>A step that is later than this does not come any more: it is not the test that the person allowed.</summary>
    internal static readonly TimeSpan MostLate = TimeSpan.FromSeconds(1);

    /// <summary>Runs the steps, and ends when the time of the test is over.</summary>
    /// <param name="steps">When each step comes, in seconds, in order.</param>
    /// <param name="begin">What must be done first. The time of the test runs already.</param>
    /// <param name="whyOver">Why the test cannot go on, or an empty text.</param>
    /// <param name="drive">Does a step at this time. It gives why it could not, or an empty text.</param>
    /// <returns>Why the test ended early, or an empty text.</returns>
    public static async Task<string> RunAsync(
        IReadOnlyList<double> steps, double seconds, Func<Task> begin, Func<string> whyOver, Func<int, double, string> drive, TimeProvider time, CancellationToken stop)
    {
        var start = time.GetTimestamp();
        await begin();
        for (var i = 0; i <= steps.Count; i++)
        {
            var until = i < steps.Count ? steps[i] : seconds;
            double now;
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                if (whyOver() is { Length: > 0 } over) { return over; }
                now = time.GetElapsedTime(start).TotalSeconds;
                if (now >= until) { break; }
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(until - now, 0.001, Look.TotalSeconds)), time, stop);
            }

            if (i == steps.Count) { break; }
            if (now >= seconds || now - until > MostLate.TotalSeconds) { return $"The app was too slow for the step at {until:0.###} s, so it did not switch the output."; }
            if (drive(i, now) is { Length: > 0 } problem) { return problem; }
        }

        return string.Empty;
    }
}
