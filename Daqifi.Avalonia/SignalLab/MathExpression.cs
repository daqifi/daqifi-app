using System.Text.RegularExpressions;
using Daqifi.Desktop.Channel;
using NCalc;

namespace Daqifi.SignalLab;

/// <summary>
/// The formula of a math channel, such as <c>AI0 - AI1</c>. It has the same syntax, limits and messages
/// as the SCALING box of a channel, because the same code reads it.
/// </summary>
public sealed partial class MathExpression
{
    private readonly Expression _expression;
    private readonly string[] _parameters;

    private MathExpression(Expression expression, string[] parameters, string[] inputs)
    {
        _expression = expression;
        _parameters = parameters;
        Inputs = inputs;
    }

    /// <summary>The channels that the formula uses, each one time, as <c>channels</c> spells them.</summary>
    public IReadOnlyList<string> Inputs { get; }

    /// <summary>Reads a formula, or says why it cannot be used.</summary>
    /// <param name="text">What the user typed. A name with a space is written in brackets: <c>[Motor temp]</c>.</param>
    /// <param name="channels">The names that the formula can use. Capital and small letters are the same.</param>
    /// <param name="expression">The formula, or null.</param>
    /// <param name="error">Why the text is refused; otherwise empty.</param>
    public static bool TryRead(string text, IReadOnlyCollection<string> channels, out MathExpression? expression, out string error)
    {
        expression = null;
        var inputs = new List<string>();

        // Each channel gets a name that no function or operator has, so a channel can be called "Max".
        var translated = NameOrText().Replace(text, match =>
        {
            if (match.Groups["name"] is not { Success: true, Value: var written }) { return match.Value; }
            var channel = channels.FirstOrDefault(c => string.Equals(c, written, StringComparison.Ordinal))
                ?? channels.FirstOrDefault(c => string.Equals(c, written, StringComparison.OrdinalIgnoreCase));
            if (channel is null) { return match.Value; }
            var at = inputs.IndexOf(channel);
            if (at < 0)
            {
                at = inputs.Count;
                inputs.Add(channel);
            }

            return Parameter(at);
        });

        var parameters = Enumerable.Range(0, inputs.Count).Select(Parameter).ToArray();
        var hint = channels.Count == 0 ? "NO CHANNEL IS ON" : $"USE {string.Join(", ", channels.Take(3))}{(channels.Count > 3 ? "..." : "")}";
        if (!AbstractChannel.TryReadExpression(translated, parameters, hint, out var read, out error)) { return false; }
        if (inputs.Count == 0)
        {
            error = $"NAME A CHANNEL: {hint}";
            return false;
        }

        expression = new MathExpression(read!, parameters, [.. inputs]);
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

    // A string, then a name in brackets, then a plain name that is not a function.
    [GeneratedRegex("""'(?:\\.|[^'\\])*'|"(?:\\.|[^"\\])*"|\[(?<name>[^\]]*)\]|\{(?<name>[^}]*)\}|(?<![\w.])(?<name>[A-Za-z_]\w*)(?!\w|\s*\()""")]
    private static partial Regex NameOrText();
}
