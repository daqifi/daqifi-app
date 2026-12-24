using Daqifi.SignalLab;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

public class MathExpressionTests
{
    private static readonly string[] Channels = ["AI0", "AI1", "Motor temp", "Max"];

    [Theory]
    [InlineData("AI0 - AI1", 3, 4, -1)]
    [InlineData("ai0*Ai1", 3, 4, 12)]
    [InlineData("sqrt(AI0^2 + AI1^2)", 3, 4, 5)]
    [InlineData("(AI0+AI1)/2", 3, 4, 3.5)]
    [InlineData("AI0 * 2 * pi + 0 * AI1", 1, 0, 2 * Math.PI)]
    [InlineData("10^-AI0 + 0*AI1", 2, 0, 0.01)]
    public void Formula_GivesItsValue(string text, double a, double b, double expected)
    {
        Assert.True(MathExpression.TryRead(text, Channels, out var expression, out var error), error);
        Assert.Equal(["AI0", "AI1"], expression!.Inputs);
        Assert.Equal(expected, expression.Evaluate([a, b]), 1e-12);
    }

    /// <summary>The same reader is behind the SCALING box of a channel. With a point (100000.0) the result is right.</summary>
    [Fact(Skip = "Known error: NCalc computes a product of two whole numbers with 32 bits, and this gives 1410065408 (docs/signal-lab-accuracy.md).")]
    public void LargeWholeNumbers_KeepTheirValue()
    {
        Assert.True(MathExpression.TryRead("100000 * 100000 * AI0", Channels, out var expression, out _));
        Assert.Equal(1e10, expression!.Evaluate([1]));
    }

    [Fact]
    public void NameWithASpace_IsWrittenInBrackets()
    {
        Assert.True(MathExpression.TryRead("[Motor temp] * 1.8 + 32", Channels, out var expression, out _));
        Assert.Equal(["Motor temp"], expression!.Inputs);
        Assert.Equal(212, expression.Evaluate([100]), 1e-9);
    }

    [Fact]
    public void ChannelWithTheNameOfAFunction_DoesNotHideTheFunction()
    {
        Assert.True(MathExpression.TryRead("Max(AI0, Max)", Channels, out var expression, out var error), error);
        Assert.Equal(["AI0", "Max"], expression!.Inputs);
        Assert.Equal(7, expression.Evaluate([3, 7]));
    }

    [Theory]
    [InlineData("AI0 - AI9", "UNKNOWN NAME AI9, USE AI0, AI1, Motor temp...")]
    [InlineData("AI0 - x", "UNKNOWN NAME x, USE AI0, AI1, Motor temp...")]
    [InlineData("1 + 2", "NAME A CHANNEL: USE AI0, AI1, Motor temp...")]
    [InlineData("2AI0", "WRITE * TO MULTIPLY: 2*x, NOT 2x")]
    [InlineData("2(AI0)", "WRITE * TO MULTIPLY: 2*x, NOT 2x")]
    [InlineData("AI0 ^ 2 ^ 3", "USE PARENTHESES FOR A POWER OF A POWER: (x^2)^3")]
    [InlineData("", "INVALID EXPRESSION")]
    [InlineData("Foo(AI0)", "UNKNOWN FUNCTION Foo")]
    public void BadFormula_SaysWhy(string text, string expected)
    {
        Assert.False(MathExpression.TryRead(text, Channels, out var expression, out var error));
        Assert.Null(expression);
        Assert.StartsWith(expected, error);
    }

    [Theory]
    [InlineData("sqrt(AI0)", -1)]
    [InlineData("1/AI0", 0)]
    [InlineData("Ln(AI0)", 0)]
    public void NoFiniteResult_IsNaN(string text, double input)
    {
        Assert.True(MathExpression.TryRead(text, Channels, out var expression, out _));
        Assert.True(double.IsNaN(expression!.Evaluate([input])));
        Assert.True(double.IsFinite(expression.Evaluate([1])));
    }
}
