using System.Globalization;
using System.Text.RegularExpressions;
using Daqifi.Desktop.Channel;
using Daqifi.SignalLab.Analysis;
using NCalc;

namespace Daqifi.SignalLab;

/// <summary>
/// The formula of a math channel, such as <c>AI0 - AI1</c>. It has the same syntax, limits and messages
/// as the SCALING box of a channel, because the same code reads it. One function is only here, because it needs more than
/// one sample: <c>freq(AI0, 1, 2)</c> is the frequency of the pulses on AI0.
/// </summary>
public sealed partial class MathExpression
{
    private readonly Expression _expression;
    private readonly string[] _parameters;

    private MathExpression(Expression expression, string[] parameters, string[] inputs, PulseLevels?[] pulses)
    {
        _expression = expression;
        _parameters = parameters;
        Inputs = inputs;
        Pulses = pulses;
    }

    /// <summary>
    /// The channels that the formula uses, as <c>channels</c> spells them. Each has one place for its value, and one for
    /// each <c>freq</c> of it.
    /// </summary>
    public IReadOnlyList<string> Inputs { get; }

    /// <summary>For each of <see cref="Inputs"/>: null for its value, or the levels when the formula wants its frequency.</summary>
    public IReadOnlyList<PulseLevels?> Pulses { get; }

    /// <summary>Reads a formula, or says why it cannot be used.</summary>
    /// <param name="text">What the user typed. A name with a space is written in brackets: <c>[Motor temp]</c>.</param>
    /// <param name="channels">The names that the formula can use. Capital and small letters are the same.</param>
    /// <param name="expression">The formula, or null.</param>
    /// <param name="error">Why the text is refused; otherwise empty.</param>
    public static bool TryRead(string text, IReadOnlyCollection<string> channels, out MathExpression? expression, out string error)
    {
        expression = null;
        var inputs = new List<(string Channel, PulseLevels? Pulses)>();
        string? pulseError = null;
        var hint = channels.Count == 0 ? "NO CHANNEL IS ON" : $"USE {string.Join(", ", channels.Take(3))}{(channels.Count > 3 ? "..." : "")}";

        // Each channel gets a name that no function or operator has, so a channel can be called "Max".
        var translated = NameOrText().Replace(text, match =>
        {
            if (match.Groups["name"] is not { Success: true, Value: var written }) { return match.Value; }
            var channel = channels.FirstOrDefault(c => string.Equals(c, written, StringComparison.Ordinal))
                ?? channels.FirstOrDefault(c => string.Equals(c, written, StringComparison.OrdinalIgnoreCase));
            if (channel is null)
            {
                if (match.Groups["low"].Success) { pulseError = $"UNKNOWN NAME {written}, {hint}"; }
                return match.Value;
            }

            PulseLevels? pulses = null;
            if (match.Groups["low"].Success)
            {
                pulses = new PulseLevels(Number(match.Groups["low"]), Number(match.Groups["high"]));
                if (pulses.Value.Low >= pulses.Value.High) { pulseError = "GIVE freq THE LOW LEVEL FIRST, THEN THE HIGH ONE"; }
            }

            var at = inputs.IndexOf((channel, pulses));
            if (at < 0)
            {
                at = inputs.Count;
                inputs.Add((channel, pulses));
            }

            return Parameter(at);
        });

        var parameters = Enumerable.Range(0, inputs.Count).Select(Parameter).ToArray();
        if (pulseError is null && Frequency().IsMatch(translated))
        {
            pulseError = $"WRITE freq({(channels.Count == 0 ? "AI0" : Written(channels.First()))}, 1, 2): THE CHANNEL, A LOW LEVEL AND A HIGH ONE";
        }

        if (pulseError is not null)
        {
            error = pulseError;
            return false;
        }

        if (!AbstractChannel.TryReadExpression(translated, parameters, hint, out var read, out error)) { return false; }
        if (inputs.Count == 0)
        {
            error = $"NAME A CHANNEL: {hint}";
            return false;
        }

        expression = new MathExpression(read!, parameters, [.. inputs.Select(i => i.Channel)], [.. inputs.Select(i => i.Pulses)]);
        return true;
    }

    /// <summary>
    /// The value of the formula for one value of each of <see cref="Inputs"/>, or NaN when it has none, for
    /// example the root of a negative number. One thread at a time can use it.
    /// </summary>
    public double Evaluate(ReadOnlySpan<double> inputs)
    {
        for (var i = 0; i < _parameters.Length; i++) { _expression.Parameters[_parameters[i]] = inputs[i]; }
        try
        {
            var value = Convert.ToDouble(_expression.Evaluate());
            return double.IsFinite(value) ? value : double.NaN;
        }
        catch (Exception)
        {
            // A formula can fail for some values only. That is a property of the sample (#540).
            return double.NaN;
        }
    }

    // A plain name, not a [name]: the reader's rules for signs and for a missing * look for plain names.
    private static string Parameter(int index) => $"_ch{index}_";

    private static double Number(Group text) => double.Parse(text.Value, CultureInfo.InvariantCulture);

    /// <summary>How the user writes a name in a formula: in brackets, unless it is one plain word.</summary>
    internal static string Written(string name) => PlainName().IsMatch(name) ? name : $"[{name}]";

    // A string, then freq of a channel, then a name in brackets, then a plain name that is not a function.
    [GeneratedRegex("""'(?:\\.|[^'\\])*'|"(?:\\.|[^"\\])*"|(?<![\w.])(?i:freq)\s*\(\s*(?:\[(?<name>[^\]]*)\]|(?<name>[A-Za-z_]\w*))\s*,\s*(?<low>-?\d+(?:\.\d+)?)\s*,\s*(?<high>-?\d+(?:\.\d+)?)\s*\)|\[(?<name>[^\]]*)\]|\{(?<name>[^}]*)\}|(?<![\w.])(?<name>[A-Za-z_]\w*)(?!\w|\s*\()""")]
    private static partial Regex NameOrText();

    // What is left of a freq that is not written as it must be.
    [GeneratedRegex(@"(?<![\w.])freq\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex Frequency();

    [GeneratedRegex(@"^[A-Za-z_]\w*$")]
    private static partial Regex PlainName();
}
