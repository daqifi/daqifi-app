using System.Globalization;
using System.Text.RegularExpressions;
using NCalc;
using NCalc.Exceptions;

namespace Daqifi.Desktop.Channel;

/// <summary>
/// The one place that turns the text of a SCALING box into an NCalc expression and evaluates it.
/// The check at entry, the scaling of each live sample and the import of an SD card log (#1345) all
/// use it, so they cannot disagree (#1276).
/// </summary>
internal static partial class ScaleExpressionReader
{
    /// <summary>The one input of a scale expression: the raw value.</summary>
    internal static readonly IReadOnlyList<string> ScaleInput = ["x"];

    private const string PowerOfPowerMessage = "USE PARENTHESES FOR A POWER OF A POWER: (x^2)^3";
    private const string SignedExponentMessage = "USE PARENTHESES FOR A SIGN IN AN EXPONENT: 10^(-x)";
    private const string MultiplyMessage = "WRITE * TO MULTIPLY: 2*x, NOT 2x";
    private const string DecimalPointMessage = "USE A POINT FOR DECIMALS: 0.5, NOT 0,5";

    /// <summary>
    /// Makes the expression for <paramref name="text"/> and evaluates it one time.
    /// </summary>
    /// <remarks>
    /// <c>^</c> is the power operator here, as in a spreadsheet or MATLAB. NCalc spells that
    /// <c>**</c> and reads <c>^</c> as a bitwise XOR, which changed 3.7 into 6 for <c>x^2</c> with
    /// no error. The text the user typed does not change: only NCalc sees the translation, and only
    /// when the text changes, never for a sample.
    /// </remarks>
    /// <param name="text">The text of the box, already inside the length and nesting limits.</param>
    /// <param name="inputs">The names that get a value for each sample.</param>
    /// <param name="nameHint">What the message about an unknown name tells the user to write.</param>
    /// <param name="expression">The expression, or null when the text is refused.</param>
    /// <param name="error">Why the text is refused, for the label under the box; otherwise empty.</param>
    internal static bool TryRead(
        string text, IReadOnlyList<string> inputs, string nameHint, out Expression? expression, out string error)
    {
        expression = null;

        // The text with no spaces, and with 0 for each string and [name]: what is left has only
        // operators, numbers, names and parentheses, so the patterns below can read it.
        var bare = SpaceOrLiteral().Replace(text, m => string.IsNullOrWhiteSpace(m.Value) ? "" : "0");

        // 2^3^2 is 64 in Excel and MATLAB, and 512 in Python and NCalc. NCalc also reads x**-2**2
        // as x**4, which is wrong in all of them. No answer is safe to record, so ask.
        if (PowerOfPower().IsMatch(bare))
        {
            error = PowerOfPowerMessage;
            return false;
        }

        // Phone keyboards start a line with a capital letter, hence X as well as x. Done in the text
        // because a dictionary that ignores case makes the lookup of x slower for each sample.
        var translated = CaretOrNameOrLiteral().Replace(text, m => m.Value switch
        {
            "^" => "**",
            "X" or "PI" or "Pi" => m.Value.ToLowerInvariant(),
            _ => m.Value
        });

        // NCalc reads a sign after ** only before a number, so 10^-x needs 10**(-x). Outermost
        // first; each pass then finds the ones inside the groups of the pass before.
        for (var before = string.Empty; before != translated;)
        {
            before = translated;
            translated = SignedExponent().Replace(
                before, m => m.Groups["signed"] is { Success: true, Value: var signed } ? $"**({signed})" : m.Value);
        }

        // NoCache, because UseDoubles changes the tree, which the cache shares between expressions.
        var candidate = new Expression(translated,
            ExpressionOptions.IgnoreCaseAtBuiltInFunctions | ExpressionOptions.NoCache)
        {
            Parameters = { ["pi"] = Math.PI }
        };

        try
        {
            // Null when the text is not readable: the check then throws the reason.
            candidate.LogicalExpression = candidate.GetLogicalExpression();
            UseDoubles(candidate.LogicalExpression);
            foreach (var input in inputs) { candidate.Parameters[input] = 1.0; }
            _ = Convert.ToDouble(candidate.Evaluate());
            expression = candidate;
            error = string.Empty;
            return true;
        }
        catch (NCalcFunctionNotFoundException ex)
        {
            error = $"UNKNOWN FUNCTION {ex.FunctionName}";
        }
        catch (NCalcParameterNotDefinedException ex)
        {
            error = $"UNKNOWN NAME {ex.ParameterName}, {nameHint}";
        }
        catch (NCalcEvaluationException ex) when (ex.Message.Contains("() takes", StringComparison.Ordinal))
        {
            // "Pow() takes exactly 2 arguments"
            error = ex.Message.ToUpperInvariant();
        }
        catch (Exception)
        {
            // Name one of the last two usual mistakes only if its correction makes the text readable.
            error = BareSignedExponent().IsMatch(translated) ? SignedExponentMessage
                : IsCorrectedBy(MissingMultiply(), "$&*") ? MultiplyMessage
                : IsCorrectedBy(DecimalComma(), ".") ? DecimalPointMessage
                : AbstractChannel.InvalidExpressionMessage;
        }

        return false;

        bool IsCorrectedBy(Regex mistake, string correction) =>
            mistake.IsMatch(bare) && !new Expression(mistake.Replace(bare, correction)).HasErrors();
    }

    /// <summary>
    /// Makes each whole number in the expression a double, as x is. NCalc reads it as an integer, and
    /// an integer product wraps with no error: 3600*1000*1000*x gave -694967296 for 1.
    /// </summary>
    private static void UseDoubles(LogicalExpression? node)
    {
        switch (node)
        {
            case ValueExpression { Value: int or long } number:
                number.Value = Convert.ToDouble(number.Value);
                break;
            case UnaryExpression unary:
                UseDoubles(unary.Expression);
                break;
            case BinaryExpression binary:
                UseDoubles(binary.LeftExpression);
                UseDoubles(binary.RightExpression);
                if (binary.Type == BinaryExpressionType.Div)
                {
                    // NCalc divides a comparison by an integer only: (x > 2)/10. An integer 1 first
                    // makes its value a double, and changes no other value.
                    binary.LeftExpression = new BinaryExpression(
                        BinaryExpressionType.Div, binary.LeftExpression, new ValueExpression(1));
                }

                break;
            case TernaryExpression ternary:
                UseDoubles(ternary.LeftExpression);
                UseDoubles(ternary.MiddleExpression);
                UseDoubles(ternary.RightExpression);
                break;
            case Function function:
                UseDoubles(function.Parameters);
                break;
            case LogicalExpressionList list:
                foreach (var item in list) { UseDoubles(item); }
                break;
        }
    }

    /// <summary>The value of <paramref name="expression"/> for the raw value <paramref name="x"/>.</summary>
    internal static double Evaluate(Expression expression, double x)
    {
        expression.Parameters["x"] = x;
        return Convert.ToDouble(expression.Evaluate());
    }

    /// <summary>
    /// Scales one value. False when a valid expression has no finite result for this value (the root
    /// of a negative number, 1 / x at zero); the caller must then drop the value (#540).
    /// </summary>
    /// <param name="reason">Why there is no result, for the log; otherwise empty.</param>
    internal static bool TryScale(Expression expression, double x, out double scaled, out string reason)
    {
        reason = string.Empty;
        try
        {
            scaled = Evaluate(expression, x);
            if (double.IsFinite(scaled))
            {
                return true;
            }

            reason = $"the scale expression gave {scaled.ToString("R", CultureInfo.InvariantCulture)} " +
                     $"for the input {x.ToString("R", CultureInfo.InvariantCulture)}";
        }
        catch (Exception ex)
        {
            scaled = double.NaN;
            reason = $"the scale expression failed: {ex.Message}";
        }

        return false;
    }

    /// <summary>
    /// The decimals, 3 to 6, that show 4 significant digits of the range of results that
    /// <paramref name="expression"/> gives for an analog input (-10 V to 10 V). A result below 0.001 does
    /// not read as 0.000 then, and all values of one channel have the same decimals.
    /// </summary>
    internal static byte DecimalsOf(Expression expression)
    {
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        foreach (var volts in (ReadOnlySpan<double>)[-10, -5, -1, 0, 1, 5, 10])
        {
            // An expression can have no result for some of them, such as the root of a negative value.
            if (!TryScale(expression, volts, out var scaled, out _)) { continue; }
            min = Math.Min(min, scaled);
            max = Math.Max(max, scaled);
        }

        var range = max - min;
        return range > 0 && double.IsFinite(range)
            ? (byte)Math.Clamp(3 - Math.Floor(Math.Log10(range)), 3, 6)
            : (byte)3;
    }

    // NCalc's two forms of string (with \ as the escape) and its two forms of delimited name.
    private const string Literal = @"'(?:\\.|[^'\\])*'|""(?:\\.|[^""\\])*""|\[[^\]]*\]|\{[^}]*\}";

    [GeneratedRegex(@"\^|\b(?:X|PI|Pi)\b|" + Literal)]
    private static partial Regex CaretOrNameOrLiteral();

    [GeneratedRegex(@"\s+|" + Literal)]
    private static partial Regex SpaceOrLiteral();

    // A power operator, its operand (a number, a name, a function call or a group in parentheses,
    // each with an optional sign) and then a power operator again.
    [GeneratedRegex(@"(?:\^|\*\*)[+-]*(?:[\d.]+[eE][+-]\d+|[\w.]*)"
        + @"(?:\((?>[^()]+|(?<open>\()|(?<-open>\)))*(?(open)(?!))\))?!*(?:\^|\*\*)")]
    private static partial Regex PowerOfPower();

    // One group in parentheses, with the groups inside it.
    private const string Group = @"\((?>[^()'""\[{]+|" + Literal + @"|(?<open>\()|(?<-open>\)))*(?(open)(?!))\)";

    // A power operator, a sign, and then one name, function call or group. Not before a factorial:
    // 2^-x! has two meanings, so that text is refused with a reason. A string is skipped.
    [GeneratedRegex(Literal + @"|\*\*\s*(?<signed>[+-][+\-\s]*(?>[A-Za-z_]\w*(?:\s*" + Group + ")?|" + Group + @"))(?!\s*!(?!=))")]
    private static partial Regex SignedExponent();

    [GeneratedRegex(@"\*\*\s*[+-][+\-\s]*[A-Za-z_(]")]
    private static partial Regex BareSignedExponent();

    // A number that is not the end of a name (log10), or a closed parenthesis, before an operand.
    [GeneratedRegex(@"(?<![\w.])[\d.]+(?=[A-Za-z(])|\)(?=[\w(])")]
    private static partial Regex MissingMultiply();

    [GeneratedRegex(@"(?<=\d),(?=\d)")]
    private static partial Regex DecimalComma();
}
