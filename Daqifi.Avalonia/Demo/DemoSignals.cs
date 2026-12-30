namespace Daqifi.Demo;

/// <summary>
/// The signals of a <see cref="SimulatedBoard"/>. Each one is a function of the time alone, so a test knows what the
/// app must show.
/// </summary>
public static class DemoSignals
{
    /// <summary>The noise has a new value at this rate.</summary>
    private const int NoiseHz = 1000;

    /// <summary>What an analog input of the demo board measures, in volts. The first inputs are slow enough to read on a
    /// plot of 5 seconds; the fast signal, for the spectrum, is on AI3.</summary>
    public static double DemoVolts(int channel, double seconds)
    {
        double Tone(double hz, double height) => height * Math.Sin(2 * Math.PI * hz * seconds);
        // A pulse of the shape of a bell, at one moment of a beat of 0.8 seconds.
        double Pulse(double at, double width, double height) => height * Math.Exp(-Math.Pow((seconds % 0.8 - at) / width, 2));
        return channel switch
        {
            // A heart beat, a slow swing with a little mains hum, and a sine.
            0 => ToConverterStep(3.6 + Pulse(0.2, 0.025, 0.12) + Pulse(0.33, 0.012, 1) - Pulse(0.365, 0.012, 0.25) + Pulse(0.55, 0.04, 0.25)),
            1 => Volts(1, seconds),
            2 => ToConverterStep(0.6 + Tone(0.8, 0.4)),
            3 => Volts(0, seconds),
            _ => Volts(channel, seconds),
        };
    }

    /// <summary>What an analog input measures, in volts.</summary>
    public static double Volts(int channel, double seconds)
    {
        var step = Math.Round(seconds * NoiseHz);
        var random = Math.Sin(step * 12.9898 + channel * 78.233) * 43758.5453;
        var noise = random - Math.Floor(random) - 0.5;
        double Tone(double hz, double height) => height * Math.Sin(2 * Math.PI * hz * seconds);
        var value = channel switch
        {
            // A motor with an unbalance, two harmonics and the mains hum; a slow drift; a clean tone.
            0 => 2.5 + Tone(29.5, 0.9) + Tone(59, 0.25) + Tone(88.5, 0.08) + Tone(180, 0.03) + 0.05 * noise,
            1 => 1.6 + Tone(0.35, 0.5) + Tone(60, 0.03) + 0.02 * noise,
            2 => 3.4 + Tone(120, 0.2) + 0.01 * noise,
            // A sensor that holds one value, with the noise of the converter.
            3 => 0.7 + 0.0016 * Math.Sqrt(-2 * Math.Log(1 - (noise + 0.5))) * Math.Cos(step * 2.399963),
            // Past a limit for 1 second in each 10 seconds, for an alarm or a trigger.
            4 => seconds % 10 < 1 ? 3 : 1,
            _ => 2.5 + Tone(channel, 1),
        };
        return ToConverterStep(value);
    }

    /// <summary>The converter has 4096 steps on 5 V.</summary>
    private static double ToConverterStep(double volts) => Math.Round(volts * 4096 / 5) * 5 / 4096;

    /// <summary>The level of a digital line that nothing drives: each one changes half as often as the one before it.</summary>
    public static bool IsHigh(int line, double seconds) => ((long)(seconds * 4) >> line & 1) != 0;
}
