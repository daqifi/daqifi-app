using System.Globalization;

namespace Daqifi.Sensors;

/// <summary>One number that a sensor setup asks for.</summary>
/// <param name="Key">The name that <see cref="SensorKind.Expression"/> reads it by.</param>
/// <param name="Label">What the user sees.</param>
/// <param name="Unit">The unit after the box, or empty.</param>
/// <param name="Default">The value to start with, or null when only the user knows it.</param>
/// <param name="IsVoltage">The number is a voltage on the input, so the board can measure it.</param>
/// <param name="IsPositive">Zero and less have no meaning, such as for a resistor.</param>
/// <param name="IsInputLoad">The load of the board's own input. The setup asks for it only on a board where it counts.</param>
public sealed record SensorField(
    string Key, string Label, string Unit, double? Default, bool IsVoltage = false, bool IsPositive = false, bool IsInputLoad = false);

/// <summary>
/// A type of sensor or circuit, and how the app makes a scale expression from what the user knows about it. The result
/// is ordinary text for the scaling box: the app does not store the sensor, and the user can change the text.
/// </summary>
public sealed record SensorKind
{
    public required string Name { get; init; }

    /// <summary>One or two sentences: when to choose it and how it is connected.</summary>
    public required string Help { get; init; }

    public required IReadOnlyList<SensorField> Fields { get; init; }

    /// <summary>The unit to start with. Empty: the user must know it.</summary>
    public string Unit { get; init; } = string.Empty;

    /// <summary>Why the numbers together have no answer, or null.</summary>
    public Func<IReadOnlyDictionary<string, double>, string?> Check { get; init; } = static _ => null;

    /// <summary>How far apart two points are that the user can measure, or null for a sensor that has none.</summary>
    public Func<IReadOnlyDictionary<string, double>, (double Volts, double Value)>? Distance { get; init; }

    /// <summary>The scale expression. Called only with all fields filled in and <see cref="Check"/> passed.</summary>
    public required Func<IReadOnlyDictionary<string, double>, string> Expression { get; init; }

    public override string ToString() => Name;

    private const double KelvinAtZero = 273.15;

    public static IReadOnlyList<SensorKind> All { get; } =
    [
        new()
        {
            Name = "Two known points",
            Help = "For any sensor with a straight line: a load cell amplifier, a level or a pressure sensor. Give two voltages "
                + "and what each one means, from the data sheet or measured now. A sensor that is a resistor needs its own type: "
                + "its line is not straight.",
            Fields =
            [
                new("v1", "First voltage", "V", null, IsVoltage: true), new("y1", "Its value", "", null),
                new("v2", "Second voltage", "V", null, IsVoltage: true), new("y2", "Its value", "", null),
            ],
            Check = n => n["v1"] == n["v2"] ? "The two voltages must be different."
                : n["y1"] == n["y2"] ? "The two values must be different." : null,
            Distance = static n => (Math.Abs(n["v2"] - n["v1"]), Math.Abs(n["y2"] - n["y1"])),
            Expression = n => Line(n["v1"], n["y1"], n["v2"], n["y2"]),
        },
        new()
        {
            Name = "4-20 mA transmitter",
            Help = "Connect a resistor from the input to GND and lead the current of the transmitter through it. 250 ohm gives 1 to 5 V. "
                + "A broken wire reads as 0 mA. That is a value beyond the one at 4 mA: set an alarm for it.",
            Fields =
            [
                new("r", "Resistor", "Ω", 250, IsPositive: true),
                new("low", "Value at 4 mA", "", 0), new("high", "Value at 20 mA", "", 100), InputLoad,
            ],
            Check = n => n["low"] == n["high"] ? "The two values must be different." : null,
            Expression = n => Line(WithLoad(n, "r") * 0.004, n["low"], WithLoad(n, "r") * 0.020, n["high"]),
        },
        Thermistor("NTC thermistor to GND", "Connect the thermistor from the input to GND, and a fixed resistor from the input to the supply.",
            // The load is beside the thermistor, so it takes a part of the current: 1/R = (supply - x) / (fixed * x) - 1/load.
            n => $"{Number(n["fixed"] / n["r25"])} * x / ({Number(n["supply"])} - x{Times(1 + n["fixed"] / Load(n))})"),
        Thermistor("NTC thermistor to the supply", "Connect the thermistor from the input to the supply, and a fixed resistor from the input to GND.",
            n => $"{Number(WithLoad(n, "fixed") / n["r25"])} * ({Number(n["supply"])} - x) / x"),
        new()
        {
            Name = "LM35 temperature sensor",
            Help = "10 mV for each °C, and 0 V at 0 °C.",
            Unit = "°C", Fields = [], Expression = static _ => "x * 100",
        },
        new()
        {
            Name = "TMP36 temperature sensor",
            Help = "10 mV for each °C, and 0.5 V at 0 °C.",
            Unit = "°C", Fields = [], Expression = static _ => "(x - 0.5) * 100",
        },
        new()
        {
            Name = "Current sensor (Hall)",
            Help = "A sensor such as the ACS712: a voltage at no current, and a fixed step for each ampere.",
            Unit = "A",
            Fields =
            [
                new("zero", "Voltage at 0 A", "V", 2.5, IsVoltage: true),
                new("step", "Step for each ampere", "mV/A", 100, IsPositive: true),
            ],
            Expression = static n => $"(x{Plus(-n["zero"])}) * {Number(1000 / n["step"])}",
        },
        new()
        {
            Name = "Current through a shunt",
            Help = "The input measures the voltage across a small resistor in the circuit. With an amplifier, give its gain.",
            Unit = "A",
            Fields = [new("r", "Shunt resistor", "Ω", 0.1, IsPositive: true), new("gain", "Gain", "", 1, IsPositive: true)],
            Expression = static n => $"x * {Number(1 / (n["r"] * n["gain"]))}",
        },
        new()
        {
            Name = "Voltage divider",
            Help = "Two resistors that bring a higher voltage into the range of the input. The app shows the voltage before the divider.",
            Unit = "V",
            Fields =
            [
                new("top", "Resistor to the voltage", "Ω", 30000, IsPositive: true),
                new("bottom", "Resistor to GND", "Ω", 7500, IsPositive: true), InputLoad,
            ],
            Expression = static n => $"x * {Number(1 + n["top"] / WithLoad(n, "bottom"))}",
        },
    ];

    /// <summary>
    /// The resistance from an analog input of a Nyquist 1 to GND. Each input goes through 10 kΩ to the converter and from
    /// there through 10 kΩ to GND, which halves the 5 V for its 2.5 V reference (schematic v2.0.0, RP5; the data sheet
    /// says 20 kΩ too). A sensor or a divider of some kΩ gives a lower voltage with this load. One input of one board
    /// measured 19.4 kΩ, which changes a 10 kΩ thermistor at 25 °C by less than 0.4 °C. So the value of the schematic stays.
    /// </summary>
    internal const double Nyquist1InputLoad = 20_000;

    private static SensorField InputLoad => new("load", "Load of the board's input", "Ω", Nyquist1InputLoad, IsPositive: true, IsInputLoad: true);

    /// <summary>No load when the setup did not ask for it.</summary>
    private static double Load(IReadOnlyDictionary<string, double> n) => n.GetValueOrDefault("load", double.PositiveInfinity);

    /// <summary>The resistor <paramref name="key"/> from the input to GND, with the load beside it.</summary>
    private static double WithLoad(IReadOnlyDictionary<string, double> n, string key) => n[key] / (1 + n[key] / Load(n));

    /// <summary>The Beta formula. <paramref name="ratio"/> makes the text of the thermistor's resistance over R25.</summary>
    private static SensorKind Thermistor(string name, string help, Func<IReadOnlyDictionary<string, double>, string> ratio) => new()
    {
        Name = name,
        Help = help + " R25 and Beta are in its data sheet. With a broken wire the app shows a value far too cold, or none: "
            + "set an alarm for too cold also where only heat matters.",
        Unit = "°C",
        Fields =
        [
            new("r25", "R25", "Ω", 10000, IsPositive: true), new("beta", "Beta", "K", 3950, IsPositive: true),
            new("fixed", "Fixed resistor", "Ω", 10000, IsPositive: true), new("supply", "Supply", "V", 3.3, IsPositive: true),
            InputLoad,
        ],
        Expression = n =>
            $"1 / (1 / {Number(KelvinAtZero + 25)} + ln({ratio(n)}) / {Number(n["beta"])}) - {Number(KelvinAtZero)}",
    };

    /// <summary>The line through two points, as <c>x * 25 - 25</c>.</summary>
    private static string Line(double x1, double y1, double x2, double y2)
    {
        var slope = (y2 - y1) / (x2 - x1);
        var offset = y1 - slope * x1;
        // 1e-9 of the span is less than any board can measure. Without this, 0 becomes 0.0000000000000004.
        return Math.Abs(offset) < 1e-9 * Math.Abs(y2 - y1) ? $"x * {Number(slope)}" : $"x * {Number(slope)}{Plus(offset)}";
    }

    /// <summary>The expression of a sensor that a board has built in: its value is the voltage times a slope, plus an offset.</summary>
    internal static string Linear(double slope, double offset) => $"x * {Number(slope)}{Plus(offset)}";

    private static string Times(double value) => value == 1 ? string.Empty : $" * {Number(value)}";

    private static string Plus(double value) => value == 0 ? string.Empty : value < 0 ? $" - {Number(-value)}" : $" + {Number(value)}";

    /// <summary>
    /// <paramref name="value"/> with 9 digits that count, as the scaling box reads it in every country, and with no
    /// exponent: the box is for a person too.
    /// </summary>
    internal static string Number(double value)
    {
        if (value == 0) { return "0"; }
        var decimals = Math.Clamp(8 - (int)Math.Floor(Math.Log10(Math.Abs(value))), 0, 28);
        return value.ToString("0." + new string('#', decimals), CultureInfo.InvariantCulture);
    }
}
