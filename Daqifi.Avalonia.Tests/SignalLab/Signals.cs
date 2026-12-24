namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>Known signals for the signal lab tests.</summary>
internal static class Signals
{
    /// <summary>
    /// The collection of the classes that wait for the worker thread of the lab. A wait blocks one of the few
    /// threads that run all the tests, so only one of these classes runs at a time.
    /// </summary>
    internal const string SignalLabWorker = "Signal lab worker";

    /// <summary>A sine of height <paramref name="amplitude"/>, one value for each sample.</summary>
    public static double[] Sine(int count, double rate, double frequency, double amplitude, double phase = 0.3, double dc = 0) =>
        [.. Enumerable.Range(0, count).Select(n => dc + amplitude * Math.Sin(2 * Math.PI * frequency * n / rate + phase))];

    /// <summary>White noise with a Gaussian distribution, the same for each <paramref name="seed"/>.</summary>
    public static double[] Noise(int count, double rms, int seed)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, count).Select(_ =>
            rms * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()))];
    }

    public static double[] Add(double[] a, double[] b) => [.. a.Zip(b, (x, y) => x + y)];
}
