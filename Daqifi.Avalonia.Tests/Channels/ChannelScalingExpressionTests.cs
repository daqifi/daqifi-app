using Daqifi.Desktop.Channel;
using Xunit;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Channels;

/// <summary>
/// Characterisation tests for channel scaling — the user-entered expression in
/// <see cref="AbstractChannel.ScaleExpression"/> that rewrites every incoming sample before it
/// reaches the live plot, the logging database and the CSV export.
///
/// <para>
/// This path had no tests, and it is the app's only use of NCalc. That combination is the reason
/// these exist: a green build cannot detect a change in how an expression *evaluates*, so a
/// dependency bump could silently alter every scaled reading a user records. The assertions below
/// pin evaluation semantics (operators, decimal literals, built-in functions, division) rather
/// than merely checking that scaling is wired up, so they fail on a semantic drift instead of
/// passing through it.
/// </para>
/// </summary>
public class ChannelScalingExpressionTests
{
    /// <summary>
    /// A minimal concrete <see cref="AbstractChannel"/>. The real <see cref="AnalogChannel"/> and
    /// <see cref="DigitalChannel"/> each need a Core channel to construct, and none of that is
    /// relevant to expression evaluation.
    /// </summary>
    private sealed class ScalingChannel : AbstractChannel
    {
        public override string Name { get; set; } = "AI0";

        public override ChannelDirection Direction { get; set; } = ChannelDirection.Input;

        public override int Index => 0;
        public override string PhysicalName => Daqifi.Avalonia.Tests.Channels.TestChannelNames.Physical(Type, Index);

        public override ChannelType Type => ChannelType.Analog;

        // Core 2.0 makes the production IsActive read-only; a test sets this double's.
        public override bool IsActive => Active;

        public bool Active { get; set; }

        public override bool IsDigital => false;

        public override bool IsAnalog => true;
    }

    private static ScalingChannel Scaled(string expression)
    {
        var channel = new ScalingChannel { ScaleExpression = expression };
        channel.IsScalingActive = true;
        return channel;
    }

    private static double Push(AbstractChannel channel, double raw)
    {
        var sample = new DataSample { Value = raw };
        channel.ActiveSample = sample;
        return sample.Value;
    }

    /// <summary>
    /// The longest run of <em>consecutive</em> <c>(</c> in the text — the quantity NCalc's
    /// backtracking is exponential in, and the one the depth cap bounds lexically.
    /// </summary>
    /// <remarks>
    /// Deliberately not a copy of the production <c>DeepestParenthesisNesting</c>: that returns
    /// the larger of two grammar-aware readings, and a test that re-implemented it would only
    /// prove the guard agrees with itself. This reads the raw characters and nothing else, so
    /// the assertions below check the guard's <em>promise</em> — that whatever reaches the
    /// parser carries at most <see cref="AbstractChannel.MaxScaleExpressionDepth"/> consecutive
    /// <c>(</c> — against a quantity the guard does not compute.
    /// </remarks>
    private static int LongestRunOfOpenParentheses(string expression)
    {
        var longest = 0;
        var run = 0;

        foreach (var character in expression)
        {
            run = character == '(' ? run + 1 : 0;
            if (run > longest) { longest = run; }
        }

        return longest;
    }

    /// <summary>
    /// Whether one of the two counts refused the text before it could reach NCalc. Both cap
    /// refusals name themselves in the label the user sees, and neither message can be produced
    /// by any other branch of the setter — so the message is a load-independent statement about
    /// <em>which</em> code path ran, which is what these tests need and what a stopwatch was
    /// previously being asked to infer.
    /// </summary>
    private static bool RefusedByACap(AbstractChannel channel) =>
        channel.ScaleExpressionError != AbstractChannel.InvalidExpressionMessage;

    // ---- Wiring -----------------------------------------------------------------------------

    [Fact]
    public void A_valid_expression_is_accepted_and_rewrites_the_sample()
    {
        var channel = Scaled("x * 2");

        Assert.True(channel.HasValidExpression);
        Assert.NotNull(channel.Expression);
        Assert.Equal(42.0, Push(channel, 21.0));
    }

    [Fact]
    public void Scaling_that_is_switched_off_leaves_the_sample_alone()
    {
        var channel = new ScalingChannel { ScaleExpression = "x * 2" };
        channel.IsScalingActive = false;

        Assert.True(channel.HasValidExpression);
        Assert.Equal(21.0, Push(channel, 21.0));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void A_blank_expression_clears_the_expression_rather_than_failing(string? expression)
    {
        // ScaleExpression is declared non-nullable, but the setter's first act is an
        // IsNullOrWhiteSpace check — so null is a case the production code deliberately handles
        // and is worth pinning alongside empty and whitespace.
        var channel = new ScalingChannel { ScaleExpression = expression! };

        Assert.False(channel.HasValidExpression);
        Assert.Null(channel.Expression);
    }

    [Theory]
    [InlineData("x *")]
    [InlineData("NotAFunction(x)")]
    [InlineData(")(")]
    public void A_malformed_expression_is_rejected_at_entry(string expression)
    {
        var channel = new ScalingChannel { ScaleExpression = expression };

        Assert.False(channel.HasValidExpression);
        Assert.Null(channel.Expression);
    }

    [Fact]
    public void A_rejected_expression_leaves_later_samples_unscaled()
    {
        var channel = Scaled("x *");

        Assert.Equal(7.0, Push(channel, 7.0));
    }

    // ---- Evaluation semantics — what a dependency bump could move ---------------------------

    [Theory]
    [InlineData("x + 1", 2.5, 3.5)]
    [InlineData("x - 1", 2.5, 1.5)]
    [InlineData("x * 3", 2.5, 7.5)]
    [InlineData("x / 4", 10.0, 2.5)]
    [InlineData("-x", 2.5, -2.5)]
    [InlineData("(x + 1) * 2", 3.0, 8.0)]
    public void Arithmetic_operators_evaluate_in_double_precision(string expression, double raw, double expected)
    {
        Assert.Equal(expected, Push(Scaled(expression), raw), precision: 10);
    }

    [Fact]
    public void A_decimal_literal_is_parsed_with_a_dot_regardless_of_the_ambient_culture()
    {
        // The expression is typed by the user into a text box and stored verbatim. If the parser
        // ever became culture-sensitive, "x * 1.5" would silently mean "x * 15" for a user on a
        // comma-decimal locale — a 10x error in recorded data with no error message anywhere.
        var previous = System.Threading.Thread.CurrentThread.CurrentCulture;
        try
        {
            System.Threading.Thread.CurrentThread.CurrentCulture =
                new System.Globalization.CultureInfo("de-DE");

            Assert.Equal(3.0, Push(Scaled("x * 1.5"), 2.0), precision: 10);
        }
        finally
        {
            System.Threading.Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("Abs(x)", -3.0, 3.0)]
    [InlineData("Sqrt(x)", 9.0, 3.0)]
    [InlineData("Pow(x, 2)", 3.0, 9.0)]
    [InlineData("Round(x, 1)", 2.349, 2.3)]
    [InlineData("Max(x, 0)", -5.0, 0.0)]
    // Raw 5 -> 0 rather than the more natural-looking -5 -> -5: an expected value equal to the
    // raw input cannot distinguish "Min evaluated correctly" from "scaling never ran at all", so
    // that form of the case passed even with the whole scaling path stubbed out.
    [InlineData("Min(x, 0)", 5.0, 0.0)]
    public void Built_in_functions_keep_their_meaning(string expression, double raw, double expected)
    {
        Assert.Equal(expected, Push(Scaled(expression), raw), precision: 10);
    }

    [Fact]
    public void Division_does_not_truncate_to_an_integer()
    {
        Assert.Equal(0.5, Push(Scaled("x / 2"), 1.0), precision: 10);
    }

    // NCalc reads a whole number as a 32-bit integer, so a product or sum of whole numbers left of x
    // wrapped above 2,147,483,647: 3600*1000*1000*x gave -694967296 for 1, with no error.
    [Theory]
    [InlineData("3600*1000*1000*x", 3600000000.0)]
    [InlineData("60*60*24*365*100*x", 3153600000.0)]
    [InlineData("x*(65536*32768)", 2147483648.0)]
    [InlineData("2147483647+1+x", 2147483649.0)]
    [InlineData("-2147483647-2+x", -2147483648.0)]
    [InlineData("-(65536*32769)*x", -2147549184.0)]
    [InlineData("9223372036854775807*2*x", 18446744073709551614.0)]
    [InlineData("0x7FFFFFFF*2*x", 4294967294.0)]
    [InlineData("max(65536*32768, x)", 2147483648.0)]
    [InlineData("if(x > 0, 65536*32768, 0)", 2147483648.0)]
    [InlineData("x > 0 ? 65536*32768 : 0", 2147483648.0)]
    // The divisor wrapped to 0, so each sample was dropped.
    [InlineData("8589934592*x/(65536*65536)", 2.0)]
    public void Whole_numbers_do_not_wrap(string expression, double expected)
    {
        var channel = Scaled(expression);

        Assert.True(channel.HasValidExpression, channel.ScaleExpressionError);
        Assert.Equal(expected, Push(channel, 1.0));
    }

    [Theory]
    [InlineData("x*(1/2)", 1.85)]
    [InlineData("x*(7%4)", 11.1)]
    [InlineData("x*3!", 22.2)]
    [InlineData("x*(6&3)", 7.4)]
    [InlineData("x*(1<<4)", 59.2)]
    [InlineData("round(x*2, 0)", 7.0)]
    [InlineData("if(2 in (1,2), x, 0)", 3.7)]
    [InlineData("(x > 2)/10", 0.1)]
    [InlineData("(x > 2)/(2*5)", 0.1)]
    public void Whole_numbers_keep_their_other_operators(string expression, double expected)
    {
        Assert.Equal(expected, Push(Scaled(expression), 3.7), 10);
    }

    // ---- What a user types: ^, lower-case functions, and a reason for each refusal (#1276) ---
    //
    // NCalc reads ^ as a bitwise XOR, so x^2 made 6 from 3.7 with no error. The app reads it as
    // the power operator, as each spreadsheet and MATLAB do.

    [Theory]
    [InlineData("x^2", 13.69)]
    [InlineData("x ^ 2", 13.69)]
    [InlineData("x**2", 13.69)]
    [InlineData("Pow(x,2)", 13.69)]
    [InlineData("pow(x,2)", 13.69)]
    [InlineData("POW(x,2)", 13.69)]
    [InlineData("sqrt(x)", 1.9235384061671343)]
    [InlineData("sin(x)", -0.5298361409084934)]
    [InlineData("abs(-x)", 3.7)]
    [InlineData("max(x,1)", 3.7)]
    [InlineData("min(x,1)", 1.0)]
    [InlineData("ln(x)", 1.308332819650179)]
    [InlineData("log10(x)", 0.568201724066995)]
    [InlineData("log(x,10)", 0.568201724066995)]
    [InlineData("X*2", 7.4)]
    [InlineData("pi*x", 11.623892818282235)]
    [InlineData("PI*x", 11.623892818282235)]
    // The sign applies after the power, as in MATLAB, Python and written mathematics. A
    // spreadsheet applies it before and gives +13.69 for the first row; (-x)^2 says that here.
    [InlineData("-x^2", -13.69)]
    [InlineData("1-x^2", -12.69)]
    [InlineData("2*-x^2", -27.38)]
    [InlineData("(-x)^2", 13.69)]
    [InlineData("2*x^3", 101.306)]
    [InlineData("x^3*2", 101.306)]
    [InlineData("x^2/2", 6.845)]
    [InlineData("x^-1", 0.27027027027027023)]
    [InlineData("x^(-1)", 0.27027027027027023)]
    [InlineData("x^0.5", 1.9235384061671343)]
    // A sign in an exponent before a name, a function call or a group: 10^-x is the pH formula.
    [InlineData("1e4*10^-x", 1.9952623149688788)]
    [InlineData("2^-x", 0.07694652583405726)]
    [InlineData("1-2^-x", 0.9230534741659427)]
    [InlineData("2 ** - x", 0.07694652583405726)]
    [InlineData("1e5*10^-(x+1)", 1.9952623149688786)]
    [InlineData("2^-sqrt(x)", 0.263607184099477)]
    [InlineData("2^-(x-10^-(x-3))", 0.08835932644915302)]
    [InlineData("x^-PI", 0.016403693195394285)]
    [InlineData("1e4*10^-X*2", 3.9905246299377577)]
    [InlineData("1/2^-x+x^2", 26.68603834169977)]
    [InlineData("if(x>1,2^-x,0)", 0.07694652583405726)]
    [InlineData("2^-if(')'==')',2,3)", 0.25)]
    [InlineData("(x+1)^2", 22.09)]
    [InlineData("x^(x-1.7)", 13.69)]
    [InlineData("sqrt(x)^2", 3.7)]
    [InlineData("(x^2)^3", 2565.726409)]
    [InlineData("x^(2^3)", 35124.7945392)]
    [InlineData("0.5*x^2 - 3*x^2 + 2^(x^2-12.69)", -32.225)]
    [InlineData("if(x^2 > 13, x^3, x)", 50.653)]
    public void An_expression_means_what_a_user_expects(string expression, double expected)
    {
        var channel = Scaled(expression);

        Assert.True(channel.HasValidExpression, channel.ScaleExpressionError);
        Assert.False(channel.ShowsScaleExpressionError);
        Assert.Equal(expected, Push(channel, 3.7), 4);
        // The box and the saved settings read this property: the text stays as typed.
        Assert.Equal(expression, channel.ScaleExpression);
    }

    [Theory]
    [InlineData("if('a^b' == 'a**b', 1, x^2)")]
    [InlineData("if(\"a^b\" == \"a**b\", 1, x^2)")]
    [InlineData("if('it\\'s ^' == 'it\\'s **', 1, x^2)")]
    public void A_caret_in_a_string_stays_a_caret(string expression)
    {
        Assert.Equal(13.69, Push(Scaled(expression), 3.7), 4);
    }

    [Fact]
    public void A_caret_after_a_quote_in_a_delimited_name_is_still_a_power()
    {
        // The quote in ['] is not the start of a string. A scan that thinks so would leave the ^
        // for NCalc to read as XOR, in a branch that the check at entry does not evaluate.
        Assert.Equal(13.69, Push(Scaled("if(x < 0, ['], 0) + x^2 + 0*Abs(if(x < 0, ['], 0))"), 3.7), 4);
    }

    [Theory]
    // 64 in Excel and MATLAB, 512 in Python.
    [InlineData("2^3^2")]
    [InlineData("x ^ 2 ^ 3")]
    // NCalc reads this one as x**4, which no convention gives.
    [InlineData("x^-2^2")]
    [InlineData("x**-2**2")]
    [InlineData("x^1e-3^2")]
    [InlineData("x^[x]^2")]
    [InlineData("x^(1+(2*x))^2")]
    [InlineData("x^sqrt(4)^2")]
    [InlineData("2^-x^2")]
    [InlineData("2^-sqrt(x)^2")]
    [InlineData("x^if(')'==')',2,3)^2")]
    public void A_power_of_a_power_without_parentheses_is_refused(string expression)
    {
        AssertRefused(expression, "USE PARENTHESES FOR A POWER OF A POWER: (x^2)^3");
    }

    [Theory]
    [InlineData("foo(x)", "UNKNOWN FUNCTION foo")]
    [InlineData("y*2", "UNKNOWN NAME y, USE x")]
    [InlineData("x2 + 1", "UNKNOWN NAME x2, USE x")]
    [InlineData("pow(x)", "POW() TAKES EXACTLY 2 ARGUMENTS")]
    [InlineData("log(x)", "LOG() TAKES EXACTLY 2 ARGUMENTS")]
    [InlineData("pow(x,0,5)", "POW() TAKES EXACTLY 2 ARGUMENTS")]
    [InlineData("2^-x!", "USE PARENTHESES FOR A SIGN IN AN EXPONENT: 10^(-x)")]
    [InlineData("2x", "WRITE * TO MULTIPLY: 2*x, NOT 2x")]
    [InlineData("1.5 x + 1", "WRITE * TO MULTIPLY: 2*x, NOT 2x")]
    [InlineData("3x^2 + 1", "WRITE * TO MULTIPLY: 2*x, NOT 2x")]
    [InlineData("2(x+1)", "WRITE * TO MULTIPLY: 2*x, NOT 2x")]
    [InlineData("(x+1)(x+2)", "WRITE * TO MULTIPLY: 2*x, NOT 2x")]
    [InlineData("x*0,5", "USE A POINT FOR DECIMALS: 0.5, NOT 0,5")]
    [InlineData("(x*0,5)", "USE A POINT FOR DECIMALS: 0.5, NOT 0,5")]
    [InlineData("2*(x + 0,5)", "USE A POINT FOR DECIMALS: 0.5, NOT 0,5")]
    // The comma and the digits here are correct, so no hint may blame them.
    [InlineData("pow(10,2)*", "INVALID EXPRESSION")]
    [InlineData("pow(x+1,2", "INVALID EXPRESSION")]
    [InlineData("log10(x)*", "INVALID EXPRESSION")]
    [InlineData("1e3*x*", "INVALID EXPRESSION")]
    // Not a number, so no sample could ever be scaled.
    [InlineData("'abc'", "INVALID EXPRESSION")]
    public void A_refusal_says_the_reason(string expression, string reason)
    {
        AssertRefused(expression, reason);
    }

    private static void AssertRefused(string expression, string reason)
    {
        var channel = Scaled(expression);

        Assert.Equal(reason, channel.ScaleExpressionError);
        Assert.True(channel.ShowsScaleExpressionError);
        Assert.Null(channel.Expression);
        // Refused: the sample keeps its raw value, as before.
        Assert.Equal(3.7, Push(channel, 3.7));
    }

    [Fact]
    public void The_length_limit_counts_the_text_as_typed()
    {
        // Each ^ becomes two characters for NCalc; the user must not lose room for that.
        var unit = "+x^2";
        var expression = "x" + string.Concat(Enumerable.Repeat(unit, 255)) + "  ";
        Assert.Equal(1023, expression.Length);

        Assert.Equal(1.0 + 255, Push(Scaled(expression), 1.0));
    }

    // ---- A sample the expression cannot scale (#540) ----------------------------------------
    //
    // A valid expression can still have no finite answer for one input: Sqrt of a negative noise
    // sample, Ln of zero, 1 / x at x = 0. NCalc returns NaN or Infinity for those WITHOUT
    // throwing, and an expression can also throw for some inputs only. Neither value may reach
    // the plot or the exported data. Before #540 the channel kept the RAW value for that sample
    // and switched scaling off for the rest of the session, so one data file held scaled values
    // followed by raw ones in the same column, with no mark at the change.

    /// <summary>
    /// The values a logger would record: what <see cref="AbstractChannel.OnChannelUpdated"/> hands
    /// on, which is the event <c>LoggingManager.HandleChannelUpdate</c> fans out to the database,
    /// the plot and the summary.
    /// </summary>
    private static List<double> RecordedValuesOf(AbstractChannel channel)
    {
        var recorded = new List<double>();
        channel.OnChannelUpdated += (_, sample) => recorded.Add(sample.Value);
        return recorded;
    }

    [Fact]
    public void A_sample_with_no_valid_result_is_not_recorded_and_scaling_stays_on()
    {
        // The exact case from the issue: Sqrt(x) over 4, -1, 9.
        var channel = Scaled("Sqrt(x)");
        var recorded = RecordedValuesOf(channel);

        Push(channel, 4.0);
        Push(channel, -1.0);
        Push(channel, 9.0);

        Assert.Equal([2.0, 3.0], recorded);
        Assert.True(channel.HasValidExpression);
    }

    [Theory]
    [InlineData("x / 0")]
    [InlineData("x / (x - x)")]
    [InlineData("Ln(x - x)")]
    public void No_non_finite_value_and_no_raw_value_is_ever_recorded(string expression)
    {
        // Every one of these is non-finite for every input, so nothing at all is recorded: not
        // the NaN or Infinity (which would poison the plot and the export), and not the raw value
        // either (which would be a number in the wrong unit).
        var channel = Scaled(expression);
        var recorded = RecordedValuesOf(channel);

        Push(channel, 1.0);
        Push(channel, 5.0);

        Assert.Empty(recorded);
        Assert.True(channel.HasValidExpression);
    }

    [Fact]
    public void An_expression_that_throws_for_every_sample_records_nothing()
    {
        // Validation evaluates with x = 1, where this returns a number, so it is accepted. For any
        // x above 1 it returns a string, and Convert.ToDouble throws on it — the catch path, not
        // the finiteness check.
        var channel = Scaled("if(x > 1, 'not a number', x)");
        Assert.True(channel.HasValidExpression);
        var recorded = RecordedValuesOf(channel);

        Push(channel, 2.0);
        Push(channel, 3.0);

        Assert.Empty(recorded);
        Assert.True(channel.HasValidExpression);
    }

    [Fact]
    public void A_dropped_sample_does_not_replace_the_last_good_sample()
    {
        // The live tile reads ActiveSample. A dropped sample must leave the last scaled reading in
        // place — the same thing the ingest guard for a non-finite device reading does (#295) —
        // rather than show the raw value in scaled units.
        var channel = Scaled("Sqrt(x)");
        var good = new DataSample { Value = 16.0 };
        channel.ActiveSample = good;

        channel.ActiveSample = new DataSample { Value = -1.0 };

        Assert.Same(good, channel.ActiveSample);
        Assert.Equal(4.0, channel.ActiveSample!.Value);
    }

    [Fact]
    public void Scaling_continues_after_a_sample_with_no_valid_result()
    {
        var channel = Scaled("x / (x - 1)");

        Push(channel, 1.0); // 1 / 0: Infinity, dropped

        // Inputs whose scaled value differs from the raw one, so "scaling still runs" and
        // "scaling switched off" cannot both pass (x = 2 would: 2 / (2 - 1) is 2).
        Assert.Equal(1.5, Push(channel, 3.0));
        Assert.Equal(1.25, Push(channel, 5.0));
    }

    /// <summary>
    /// How many times <see cref="AbstractChannel.ScaleResultsRejected"/> fired for
    /// <paramref name="channel"/> while <paramref name="act"/> ran. The event is static, so the
    /// count is filtered to this channel instance: other tests running in parallel raise it too.
    /// </summary>
    private static int NotificationsRaisedFor(AbstractChannel channel, Action act)
    {
        var raised = 0;
        void Handler(AbstractChannel source)
        {
            if (ReferenceEquals(source, channel)) { Interlocked.Increment(ref raised); }
        }

        AbstractChannel.ScaleResultsRejected += Handler;
        try
        {
            act();
        }
        finally
        {
            AbstractChannel.ScaleResultsRejected -= Handler;
        }

        return raised;
    }

    [Fact]
    public void Many_bad_samples_in_one_session_raise_one_notification()
    {
        var channel = Scaled("Sqrt(x)");

        var raised = NotificationsRaisedFor(channel, () =>
        {
            for (var i = 0; i < 50; i++)
            {
                Push(channel, -1.0);
                Push(channel, 4.0);
            }
        });

        Assert.Equal(1, raised);
        Assert.Equal(50, channel.RejectedScaleResultCount);
    }

    [Fact]
    public void An_expression_that_throws_for_every_sample_raises_one_notification()
    {
        var channel = Scaled("if(x > 1, 'not a number', x)");

        var raised = NotificationsRaisedFor(channel, () =>
        {
            Push(channel, 2.0);
            Push(channel, 3.0);
            Push(channel, 4.0);
        });

        Assert.Equal(1, raised);
        Assert.Equal(3, channel.RejectedScaleResultCount);
    }

    [Fact]
    public void A_good_sample_raises_no_notification_and_counts_nothing()
    {
        // The guard on the event: without this, "fires once" could be met by firing on the first
        // sample of every session whatever its result.
        var channel = Scaled("Sqrt(x)");

        var raised = NotificationsRaisedFor(channel, () =>
        {
            Push(channel, 4.0);
            Push(channel, 9.0);
        });

        Assert.Equal(0, raised);
        Assert.Equal(0, channel.RejectedScaleResultCount);
        Assert.False(channel.HasRejectedScaleResults);
        Assert.Equal(string.Empty, channel.RejectedScaleResultsMessage);
    }

    [Fact]
    public void A_new_session_counts_again_and_notifies_again()
    {
        // The device calls ResetRejectedScaleResults for every channel when streaming starts.
        var channel = Scaled("Sqrt(x)");

        var raised = NotificationsRaisedFor(channel, () =>
        {
            Push(channel, -1.0);
            Push(channel, -1.0);
            channel.ResetRejectedScaleResults();
            Assert.Equal(0, channel.RejectedScaleResultCount);
            Assert.False(channel.HasRejectedScaleResults);
            Push(channel, -1.0);
        });

        Assert.Equal(2, raised);
        Assert.Equal(1, channel.RejectedScaleResultCount);
    }

    [Fact]
    public void A_new_expression_starts_a_new_count()
    {
        var channel = Scaled("Sqrt(x)");
        Push(channel, -1.0);
        Assert.True(channel.HasRejectedScaleResults);

        channel.ScaleExpression = "x * 2";

        Assert.False(channel.HasRejectedScaleResults);
        Assert.Equal(0, channel.RejectedScaleResultCount);
    }

    [Fact]
    public void Editing_the_expression_while_samples_stream_never_drops_or_misscales_a_sample()
    {
        // The user types in the scaling box while the device streams: the ScaleExpression setter
        // runs on the UI thread while ActiveSample runs on the device reader thread. The setter
        // used to publish the new expression BEFORE it validated it, so a sample landing in that
        // window was scaled by text nobody had checked. Typing "x*2" passes through "x*": such a
        // sample threw, was dropped, and was counted as rejected after the setter had reset the
        // count, so the amber "no valid result" notice appeared for an expression that never
        // scaled anything.
        //
        // The reader thread pushes samples in a tight loop while the UI thread alternates two
        // valid expressions with an invalid one. Each sample's value then must be exactly one of:
        //   raw * 2 or raw * 3 — scaled by a validated expression that was installed at the time;
        //   raw                — no valid expression was installed ("x *" was refused), so the
        //                        sample is published unscaled, as with scaling switched off.
        // And no sample may be dropped: every expression here either scales every input to a
        // finite number or is refused at entry, so nothing can legitimately be rejected.
        //
        // That set alone would also accept a channel that skips scaling now and then, since raw
        // is in it. So after each edit has returned, the writer asks the reader for one SETTLED
        // sample, whose value is known exactly: raw * 2 after "x * 2", raw * 3 after "x * 3" and
        // raw after the refused "x *". The reader reads the request before it pushes that sample,
        // so the sample cannot overlap the edit.
        //
        // The bound is an iteration count, not a time: the writer makes a fixed number of edits
        // and waits for its settled sample after each, so the two threads overlap for the whole
        // run however loaded the machine is.
        var channel = Scaled("x * 2");
        var expressions = new[] { "x * 2", "x *", "x * 3", "x *" };
        var settledFactors = new[] { 2.0, 1.0, 3.0, 1.0 };
        const int edits = 2000;

        double settledFactorRequested = 0; // 0 = no settled sample requested
        long dropped = 0;
        long misscaled = 0;
        long settledWrong = 0;
        long scaledByTwo = 0;
        long scaledByThree = 0;
        var writerDone = false;
        var readerDone = false;

        var raised = NotificationsRaisedFor(channel, () =>
        {
            var reader = Task.Factory.StartNew(() =>
            {
                try
                {
                    for (var i = 0; !Volatile.Read(ref writerDone); i++)
                    {
                        var settledFactor = Volatile.Read(ref settledFactorRequested);
                        var raw = 1.0 + (i % 1000);
                        var sample = new DataSample { Value = raw };
                        channel.ActiveSample = sample;

                        var published = ReferenceEquals(channel.ActiveSample, sample);
                        if (!published) { dropped++; }
                        else if (sample.Value == raw * 2) { scaledByTwo++; }
                        else if (sample.Value == raw * 3) { scaledByThree++; }
                        else if (sample.Value != raw) { misscaled++; }

                        if (settledFactor != 0)
                        {
                            if (published && sample.Value != raw * settledFactor) { settledWrong++; }
                            Volatile.Write(ref settledFactorRequested, 0);
                        }
                    }
                }
                finally
                {
                    Volatile.Write(ref readerDone, true);
                }
            }, TaskCreationOptions.LongRunning);

            for (var edit = 0; edit < edits; edit++)
            {
                channel.ScaleExpression = expressions[edit % expressions.Length];

                Volatile.Write(ref settledFactorRequested, settledFactors[edit % settledFactors.Length]);
                SpinWait.SpinUntil(() =>
                    Volatile.Read(ref settledFactorRequested) == 0 || Volatile.Read(ref readerDone));
            }

            Volatile.Write(ref writerDone, true);
            reader.Wait();
        });

        // Positive control: the reader really ran under both valid expressions, so the zeros
        // below are about samples that were scaled, not about samples that never arrived.
        Assert.True(scaledByTwo > 0, "no sample was scaled by x * 2");
        Assert.True(scaledByThree > 0, "no sample was scaled by x * 3");

        Assert.Equal(0, dropped);
        Assert.Equal(0, misscaled);
        Assert.Equal(0, settledWrong);
        Assert.Equal(0, channel.RejectedScaleResultCount);
        Assert.Equal(0, raised);
    }

    [Fact]
    public void Scaling_switched_off_drops_nothing_and_counts_nothing()
    {
        // With scaling off the raw value IS the right value, in raw units, so it is recorded.
        var channel = new ScalingChannel { ScaleExpression = "Sqrt(x)" };
        channel.IsScalingActive = false;
        var recorded = RecordedValuesOf(channel);

        Push(channel, -1.0);

        Assert.Equal([-1.0], recorded);
        Assert.False(channel.HasRejectedScaleResults);
    }

    [Fact]
    public void The_drawer_says_how_many_samples_were_dropped_and_not_invalid_expression()
    {
        var channel = Scaled("Sqrt(x)");

        Push(channel, -1.0);
        Assert.Equal("NO VALID RESULT FOR 1 SAMPLE. THE APP DID NOT RECORD IT.", channel.RejectedScaleResultsMessage);

        Push(channel, -2.0);
        Push(channel, -3.0);
        Assert.Equal("NO VALID RESULT FOR 3 SAMPLES. THE APP DID NOT RECORD THEM.", channel.RejectedScaleResultsMessage);

        // INVALID EXPRESSION is shown only while HasValidExpression is false, and it stays true.
        Assert.True(channel.HasValidExpression);
        Assert.True(channel.HasRejectedScaleResults);
    }

    [Fact]
    public void The_drawer_label_updates_as_samples_are_dropped()
    {
        // Bindings see the count only through change notification.
        var channel = Scaled("Sqrt(x)");
        var raised = new List<string?>();
        channel.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        Push(channel, -1.0);
        Push(channel, -1.0);

        Assert.Equal(2, raised.Count(name => name == nameof(AbstractChannel.RejectedScaleResultsMessage)));
        Assert.Equal(1, raised.Count(name => name == nameof(AbstractChannel.HasRejectedScaleResults)));
    }

    [Fact]
    public void The_notification_names_the_channel()
    {
        var channel = Scaled("Sqrt(x)");

        Assert.Equal(
            "Channel AI0: the scale expression gave no valid result for some samples. " +
            "The app did not record those samples.",
            channel.RejectedScaleResultsNotification);
    }

    [Fact]
    public void The_dropped_sample_label_is_bound_on_both_heads()
    {
        // The desktop view binds by reflection, so a renamed member would leave the label blank
        // with a green build. Both heads bind SelectedChannel, typed IChannel, so the members must
        // be on the interface too.
        const string desktop = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/ChannelsPanePrototype.axaml";
        const string mobile = "Daqifi.Avalonia/Views/Mobile/ChannelsMobileView.axaml";

        foreach (var view in new[] { desktop, mobile })
        {
            BindingFacts.AssertBinds(view, "Text=\"{Binding SelectedChannel.RejectedScaleResultsMessage}\"");
            BindingFacts.AssertBinds(view, "SelectedChannel.HasRejectedScaleResults");
        }

        BindingFacts.AssertExposes(typeof(IChannel), nameof(IChannel.RejectedScaleResultsMessage));
        BindingFacts.AssertExposes(typeof(IChannel), nameof(IChannel.HasRejectedScaleResults));
    }

    // ---- When INVALID EXPRESSION shows (#1034) ------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Switching_scaling_on_over_an_empty_box_shows_no_error(string? expression)
    {
        var channel = new ScalingChannel { ScaleExpression = expression! };
        var raised = new List<string?>();
        channel.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        channel.IsScalingActive = true;

        Assert.False(channel.ShowsScaleExpressionError);
        Assert.False(channel.HasValidExpression);
        Assert.Null(channel.Expression);
        Assert.Contains(nameof(AbstractChannel.ShowsScaleExpressionError), raised);
    }

    [Fact]
    public void The_error_follows_the_typed_text()
    {
        var channel = new ScalingChannel { IsScalingActive = true };
        var raised = new List<string?>();
        channel.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        channel.ScaleExpression = "x*";
        Assert.True(channel.ShowsScaleExpressionError);

        channel.ScaleExpression = "x*2+1";
        Assert.False(channel.ShowsScaleExpressionError);

        channel.ScaleExpression = "x*";
        Assert.True(channel.ShowsScaleExpressionError);

        // Clearing the box keeps HasValidExpression false, so only the setter's own notification
        // can hide the label.
        raised.Clear();
        channel.ScaleExpression = "";
        Assert.False(channel.ShowsScaleExpressionError);
        Assert.Contains(nameof(AbstractChannel.ShowsScaleExpressionError), raised);

        // Bad text with scaling off shows nothing; switching it on shows the error.
        channel.ScaleExpression = "x*";
        channel.IsScalingActive = false;
        Assert.False(channel.ShowsScaleExpressionError);
        channel.IsScalingActive = true;
        Assert.True(channel.ShowsScaleExpressionError);
    }

    [Fact]
    public void The_error_label_is_bound_on_both_heads()
    {
        const string desktop = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/ChannelsPanePrototype.axaml";
        const string mobile = "Daqifi.Avalonia/Views/Mobile/ChannelsMobileView.axaml";

        foreach (var view in new[] { desktop, mobile })
        {
            BindingFacts.AssertBinds(view, "IsVisible=\"{Binding SelectedChannel.ShowsScaleExpressionError}\"");
        }

        BindingFacts.AssertExposes(typeof(IChannel), nameof(IChannel.ShowsScaleExpressionError));
    }

    // ---- The bounds on what reaches the parser (#311) ----------------------------------------
    //
    // NCalc's grammar backtracks exponentially over a run of unclosed '(' and recurses once per
    // nesting level, and the setter's catch cannot see either failure: an exponential parse never
    // throws, and a StackOverflowException is uncatchable — the runtime fails fast and the whole
    // process goes, taking a running logging session with it. So the tests below assert on the
    // GUARD refusing the input, which is the only thing a test host can survive asserting on.

    /// <summary>The longest valid expression that still fits the length cap exactly.</summary>
    private static string ExpressionOfLength(int length)
    {
        // "x +1+1+1..." — syntactically valid at any odd/even length, and cheap to parse.
        var text = "x " + string.Concat(Enumerable.Repeat("+1", (length - 2) / 2));
        return length % 2 == 0 ? text : text + " ";
    }

    [Fact]
    public void An_expression_at_the_length_cap_is_still_accepted()
    {
        var expression = ExpressionOfLength(AbstractChannel.MaxScaleExpressionLength);
        Assert.Equal(AbstractChannel.MaxScaleExpressionLength, expression.Length);

        var channel = Scaled(expression);

        Assert.True(channel.HasValidExpression);
        Assert.NotNull(channel.Expression);
    }

    [Fact]
    public void An_expression_past_the_length_cap_is_refused_before_it_reaches_the_parser()
    {
        // Syntactically perfect and only one character over — the refusal is the length, not the
        // grammar, which is exactly what stops a 25,600-character run of '-' from overflowing.
        var expression = ExpressionOfLength(AbstractChannel.MaxScaleExpressionLength + 1);

        var channel = Scaled(expression);

        Assert.False(channel.HasValidExpression);
        Assert.Null(channel.Expression);
        Assert.Contains("TOO LONG", channel.ScaleExpressionError, StringComparison.Ordinal);
    }

    [Fact]
    public void Nesting_at_the_depth_cap_is_still_accepted()
    {
        var depth = AbstractChannel.MaxScaleExpressionDepth;
        var channel = Scaled(new string('(', depth) + "x" + new string(')', depth));

        Assert.True(channel.HasValidExpression);
        Assert.Equal(21.0, Push(channel, 21.0));
    }

    [Fact]
    public void Nesting_past_the_depth_cap_is_refused_before_it_reaches_the_parser()
    {
        // Balanced and syntactically valid, so nothing but the depth cap can refuse it.
        var depth = AbstractChannel.MaxScaleExpressionDepth + 1;

        var channel = Scaled(new string('(', depth) + "x" + new string(')', depth));

        Assert.False(channel.HasValidExpression);
        Assert.Null(channel.Expression);
        Assert.Contains("NESTED PARENTHESES", channel.ScaleExpressionError, StringComparison.Ordinal);
    }

    [Fact]
    public void Unmatched_closing_parentheses_do_not_buy_back_nesting_depth()
    {
        // ')' before any '(' is ignored rather than driving the counter negative: what costs the
        // parser is how many parentheses are open when it starts backtracking, so ")))" followed
        // by a deep run must still be refused.
        var run = new string(')', 8) + new string('(', AbstractChannel.MaxScaleExpressionDepth + 1);

        var channel = Scaled(run);

        Assert.False(channel.HasValidExpression);
        Assert.Contains("NESTED PARENTHESES", channel.ScaleExpressionError, StringComparison.Ordinal);
    }

    [Theory]
    // Qodo review of #314. A ')' inside a string literal is text to NCalc and closes nothing, so
    // letting it decrement the depth counter let a crafted paste present more open parentheses to
    // the parser than the guard had counted: the eight quoted ')' below cancelled eight real '('
    // for the counter while the parser still had all twelve open. Both of NCalc 7.1.0's quoting
    // forms have to be skipped — it accepts '...' and "..." alike, and \ escapes inside each.
    [InlineData("((((((((')))))))))' + ((((")]
    [InlineData("((((((((\"))))))))\" + ((((")]
    [InlineData("(((((((('\\'))))))))' + ((((")]
    public void Closing_parentheses_inside_a_string_literal_do_not_buy_back_nesting_depth(string expression)
    {
        var channel = Scaled(expression);

        Assert.False(channel.HasValidExpression);
        Assert.Contains("NESTED PARENTHESES", channel.ScaleExpressionError, StringComparison.Ordinal);
    }

    [Theory]
    // Qodo's second round on #314, and the other direction from the case above. A quote inside
    // an NCalc [bracket-delimited] parameter name is NOT a string delimiter, so a scan that
    // treats it as one stays "inside a string" for the rest of the input and stops counting
    // parentheses altogether: this 19-character paste reported depth 0 while the parser was
    // handed twelve open parentheses and spent 78 seconds on them. The counting is therefore
    // done both ways and the larger answer wins.
    [InlineData("['x] + ((((((((((((")]
    [InlineData("[\"x] + ((((((((((((")]
    public void A_quote_in_a_bracketed_parameter_name_does_not_hide_open_parentheses(string expression)
    {
        var channel = Scaled(expression);

        Assert.False(channel.HasValidExpression);
        // "the parser was never entered" is the claim, and the message proves it outright: the
        // depth cap's branch calls Reject and returns before `new Expression(...)` exists, so no
        // other path in the setter can produce this text. A stopwatch used to stand in for that
        // proof and was strictly weaker — see #424.
        Assert.Contains("NESTED PARENTHESES", channel.ScaleExpressionError, StringComparison.Ordinal);
    }

    [Fact]
    public void An_input_that_gets_past_both_counts_is_still_bounded_by_them()
    {
        // The worst input found that satisfies BOTH bounds exactly — 8 open parentheses then
        // '!' to the length cap — searched for over 17 filler alphabets at 6, 7 and 8 opens, and
        // over 4,000 random strings. Measured unguarded: 1.4 s when the cap was 256 and 3.2 s now
        // that it is 1,024, against the 48 s the same setter spent on twelve bare parentheses.
        //
        // This row used to assert `elapsed < 20 s` around that 3.2 s figure, and #424 is what
        // came of it: a ubuntu agent took more than six times the measured cost and the row went
        // red with "nothing bounded the parse" on a PR that cannot reach this file. Raising the
        // ceiling would only have bought time until the next busy agent — under contention the
        // thing being timed is the scheduler, not the parse — and, worse, the assertion could
        // never have failed for the RIGHT reason either: this input satisfies both caps by
        // construction, so deleting the guard outright leaves its cost completely unchanged and
        // the old row still green. It measured the build agent and nothing else.
        //
        // What the row is actually for is in its name: the caps bound not only what they refuse
        // but the residual cost of what they let through. The production guard's own argument for
        // that (see MaxScaleExpressionDepth) is structural, not temporal — NCalc's backtracking is
        // exponential in the longest CONTIGUOUS run of '(' and linear in the length, and both of
        // those are pure functions of the text. So the bound is asserted where it lives: as a
        // post-condition on everything the guard admits to the parser. That is a lexical fact a
        // loaded agent cannot inflate, and unlike the stopwatch it goes red the moment either cap
        // stops being enforced.
        var worstUnderBothCaps = new string('(', AbstractChannel.MaxScaleExpressionDepth)
                                 + new string('!', AbstractChannel.MaxScaleExpressionLength
                                                   - AbstractChannel.MaxScaleExpressionDepth);

        // It sits exactly at both ceilings, which is what makes it the ceiling of the admitted
        // set rather than one arbitrary member of it...
        Assert.Equal(AbstractChannel.MaxScaleExpressionLength, worstUnderBothCaps.Length);
        Assert.Equal(
            AbstractChannel.MaxScaleExpressionDepth,
            LongestRunOfOpenParentheses(worstUnderBothCaps));

        // ...and it really is admitted: an ordinary parse failure, not either cap's refusal. It
        // is parsed exactly once here, because this is the ~3.2 s input and the rest of this row
        // is deliberately cheap.
        var channel = Scaled(worstUnderBothCaps);

        Assert.False(channel.HasValidExpression);
        Assert.False(RefusedByACap(channel));
        Assert.Equal(AbstractChannel.InvalidExpressionMessage, channel.ScaleExpressionError);

        // Now the post-condition itself, over a set straddling both caps. Every over-cap case is
        // the control for its own half of it: with that cap gone the input reaches the parser and
        // the row goes red. They are kept just one step past their cap on purpose — a run of 9
        // costs an unguarded parse under a second, where the 12 of #311 costs 48 s and the ~1,700
        // characters of nested parentheses abort the test host outright with an uncatchable
        // StackOverflowException, which would leave no result to report at all.
        (string Name, string Text, bool ReachesTheParser)[] cases =
        [
            ("an ordinary expression", "x * 2", true),
            ("nesting at the depth cap",
                new string('(', AbstractChannel.MaxScaleExpressionDepth) + "x"
                + new string(')', AbstractChannel.MaxScaleExpressionDepth), true),
            ("a bare run one past the depth cap",
                new string('(', AbstractChannel.MaxScaleExpressionDepth + 1), false),
            ("that run behind a bracketed parameter name",
                "['x] + " + new string('(', AbstractChannel.MaxScaleExpressionDepth + 1), false),
            ("that run behind a string literal of ')'",
                "'" + new string(')', AbstractChannel.MaxScaleExpressionDepth) + "' + "
                + new string('(', AbstractChannel.MaxScaleExpressionDepth + 1), false),
            ("text one step past the length cap",
                "x + " + new string('1', AbstractChannel.MaxScaleExpressionLength), false)
        ];

        foreach (var (name, text, reachesTheParser) in cases)
        {
            Assert.True(
                reachesTheParser == !RefusedByACap(Scaled(text)),
                reachesTheParser
                    ? $"{name}: a cap refused text that is inside both of them"
                    : $"{name}: text past a cap reached the parser");

            if (!reachesTheParser)
            {
                continue;
            }

            // Both quantities the parse cost depends on are inside their cap for anything that
            // got this far.
            Assert.True(text.Length <= AbstractChannel.MaxScaleExpressionLength,
                $"{text.Length} characters reached the parser");
            Assert.True(
                LongestRunOfOpenParentheses(text) <= AbstractChannel.MaxScaleExpressionDepth,
                $"a run of {LongestRunOfOpenParentheses(text)} consecutive '(' reached the parser");
        }
    }

    [Fact]
    public void Whether_an_expression_is_accepted_depends_on_its_text_and_nothing_else()
    {
        // The regression this pins is a defect this PR shipped and then removed: the parse used to
        // run under a 250 ms wall-clock deadline, and a budget started before the parse is charged
        // for scheduling delay, GC and JIT as well as for the expression. Measured on a starved
        // 12-core machine, a cold `x / 0` — five characters — was refused in 19 of 30 runs and the
        // label told the user it was TOO COMPLEX. A guard that refuses valid input is a worse
        // defect than the freeze it insures against.
        //
        // So: every refusal reason must be a property of the text, and the same text must get the
        // same answer every time. Both bounds are pure functions of the string, which is what
        // makes this deterministic rather than merely usually-true.
        var reasons = new[]
        {
            AbstractChannel.InvalidExpressionMessage,
            $"EXPRESSION TOO LONG (LIMIT {AbstractChannel.MaxScaleExpressionLength} CHARACTERS)",
            $"TOO MANY NESTED PARENTHESES (LIMIT {AbstractChannel.MaxScaleExpressionDepth})"
        };

        // Every one of these is refused or accepted without the parser doing real work, so the
        // repetition below stays cheap. The one input that does cost the parser a second is
        // covered by An_input_that_gets_past_both_counts_is_still_bounded_by_them, which runs it
        // once rather than 64 times.
        var inputs = new[]
        {
            "x / 0", "x * 2", "x", "x * 2 + 1", "(x + 1) * 2", "x *", new string('(', 12),
            new string('(', 900) + "x" + new string(')', 900)
        };

        foreach (var input in inputs)
        {
            var first = Scaled(input);
            Assert.Contains(first.ScaleExpressionError, reasons);

            // Repeat under contention. Before the fix the verdict for a given string could differ
            // between two runs on the same machine; it cannot now.
            var verdicts = new System.Collections.Concurrent.ConcurrentBag<(bool, string)>();
            Parallel.For(0, 64,
                new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount * 4 },
                _ =>
                {
                    var channel = Scaled(input);
                    verdicts.Add((channel.HasValidExpression, channel.ScaleExpressionError));
                });

            Assert.All(verdicts, verdict =>
                Assert.Equal((first.HasValidExpression, first.ScaleExpressionError), verdict));
        }
    }

    [Theory]
    // The lexical guarantee the depth cap actually provides, and the reason no wall-clock backstop
    // is needed beside it. Because the raw character reading is one of the two the guard maximises
    // over, and it only ever decrements one per ')' with a floor at zero, a run of k consecutive
    // '(' always reads as at least k — whatever precedes it, and whatever NCalc's grammar thinks
    // the surrounding text means. Every shape below tries to drive the counter to zero first and
    // then present a run past the cap; none can.
    [InlineData("(((((((((")]
    [InlineData("))))))))))(((((((((")]
    [InlineData("(((()))) + (((((((((")]
    [InlineData("['x] + (((((((((")]
    [InlineData("'))))))))' + (((((((((")]
    [InlineData("[))))))))] + (((((((((")]
    [InlineData("x + \")))))))))\" + (((((((((")]
    public void A_run_past_the_depth_cap_cannot_be_hidden_from_the_guard(string expression)
    {
        var channel = Scaled(expression);

        Assert.False(channel.HasValidExpression);
        // Same as above: the cap's own message is the proof the parser was never entered, and it
        // is a fact about which branch ran rather than about how fast the machine is.
        Assert.Contains("NESTED PARENTHESES", channel.ScaleExpressionError, StringComparison.Ordinal);
        Assert.True(LongestRunOfOpenParentheses(expression) > AbstractChannel.MaxScaleExpressionDepth,
            "the case is only meaningful if the text really does carry a run past the cap");
    }

    [Fact]
    public void A_calibration_is_accepted_however_busy_the_machine_is()
    {
        const string steinhartHart =
            "1 / (0.001129148 + 0.000234125 * Ln(10000 * (1023 / x - 1)) + " +
            "0.0000000876741 * Pow(Ln(10000 * (1023 / x - 1)), 3)) - 273.15";

        Assert.True(Scaled(steinhartHart).HasValidExpression);
        Assert.True(Scaled("x * 2 + 1").HasValidExpression);
        Assert.True(Scaled("x / 0").HasValidExpression);
    }

    [Theory]
    [InlineData("x * if('a' == 'a', 2, 3)")]
    [InlineData("x * if(\"a\" == \"a\", 2, 3)")]
    public void A_string_literal_is_still_ordinary_text_the_guard_lets_through(string expression)
    {
        // The control the assertions above need: skipping literals must not make the guard
        // paranoid about an expression that merely contains a quote. Nesting depth 1, and it has
        // to keep parsing and evaluating exactly as before.
        var channel = Scaled(expression);

        Assert.True(channel.HasValidExpression);
        Assert.Equal(6.0, Push(channel, 3.0));
    }

    [Fact]
    public void The_twelve_character_paste_that_wedged_the_UI_for_fifty_seconds_returns_at_once()
    {
        // Measured against this same setter before the guard: 0.07 s at 4 open parentheses,
        // 0.69 s at 8, 3.6 s at 10, 48.5 s at 12 — on the UI thread, so the window stopped
        // painting and logging could not be stopped.
        //
        // The regression to catch is "the parser was entered", and this used to be asserted with
        // a 5 s stopwatch. That was the weaker of the two available checks in both directions:
        // it passes on a busy agent only by luck, and — because a 12-paren run is a syntax error
        // either way — HasValidExpression alone is false whether the guard refused it or NCalc
        // did, so the timer was the only thing separating the two. Naming the cap's own message
        // separates them outright and cannot be perturbed by load (#424).
        var channel = Scaled(new string('(', 12));

        Assert.False(channel.HasValidExpression);
        Assert.Equal(
            $"TOO MANY NESTED PARENTHESES (LIMIT {AbstractChannel.MaxScaleExpressionDepth})",
            channel.ScaleExpressionError);
    }

    /// <summary>
    /// The crash half. This asserts the <em>guard</em> refuses the input, not that the input
    /// crashes: a test that actually let this reach NCalc would abort the test host with an
    /// uncatchable <c>StackOverflowException</c> and there would be no result to report.
    ///
    /// <para>
    /// That the unguarded input really does abort was confirmed separately, out of process,
    /// against the built <c>Daqifi.Avalonia.dll</c> at this branch's merge base: assigning
    /// <c>new string('(', 900) + "x" + new string(')', 900)</c> to this property exited 134
    /// (SIGABRT) with <c>Stack overflow.</c> and 26,648 frames of
    /// <c>NCalc.LogicalExpressionParser</c>/<c>Parlot.Fluent</c>, and a <c>catch (Exception)</c>
    /// wrapped around the assignment did not run.
    /// </para>
    /// </summary>
    [Fact]
    public void The_paste_that_aborted_the_process_is_refused_by_the_guard_and_never_parsed()
    {
        var text = new string('(', 900) + "x" + new string(')', 900);

        var channel = Scaled(text);

        Assert.False(channel.HasValidExpression);
        Assert.Null(channel.Expression);
        // Length is checked first, so that is the reason the user is given for this one.
        Assert.Contains("TOO LONG", channel.ScaleExpressionError, StringComparison.Ordinal);
    }

    [Fact]
    public void An_ordinary_syntax_error_still_reads_exactly_as_it_did_before()
    {
        var channel = Scaled("x *");

        Assert.False(channel.HasValidExpression);
        Assert.Equal("INVALID EXPRESSION", channel.ScaleExpressionError);
    }

    [Fact]
    public void A_calibration_a_real_user_would_write_is_well_inside_both_bounds()
    {
        // Steinhart-Hart: 124 characters and 4 levels of nesting, against caps of 1,024 and 8.
        const string steinhartHart =
            "1 / (0.001129148 + 0.000234125 * Ln(10000 * (1023 / x - 1)) + " +
            "0.0000000876741 * Pow(Ln(10000 * (1023 / x - 1)), 3)) - 273.15";

        Assert.Equal(124, steinhartHart.Length);
        Assert.True(steinhartHart.Length < AbstractChannel.MaxScaleExpressionLength);

        var channel = Scaled(steinhartHart);

        Assert.True(channel.HasValidExpression);
        var scaled = Push(channel, 512.0);
        Assert.True(double.IsFinite(scaled));
        Assert.NotEqual(512.0, scaled);
    }

    /// <summary>
    /// The other main class of calibration a DAQ user writes, and the defect #316 reported: the
    /// length cap was sized against a thermistor conversion and thermocouple linearisation is
    /// longer, so a published NIST polynomial was refused as "too long". These are the real
    /// formulas, at the lengths they actually have.
    /// </summary>
    public static TheoryData<string, int, string> RealThermocoupleCalibrations() => new()
    {
        // The exact expression from #316: type-K direct, ITS-90 0-1372 C, degree 9 plus the
        // Gaussian term, at 7 significant figures. 267 characters, so the 256-cap refused it by
        // 11. Nesting 2, and it parses in single-digit milliseconds - nothing about it is
        // dangerous, and length was the only thing standing in its way.
        {
            "type-K direct, ITS-90, 7 significant figures",
            267,
            "-1.760041E1 + 3.892021E1*x + 1.855877E-2*Pow(x,2) - 9.945759E-5*Pow(x,3) "
            + "+ 3.184094E-7*Pow(x,4) - 5.607284E-10*Pow(x,5) + 5.607506E-13*Pow(x,6) "
            + "- 3.202072E-16*Pow(x,7) + 9.715115E-20*Pow(x,8) - 1.210472E-23*Pow(x,9) "
            + "+ 1.185976E-1*Exp(-1.183432E-4*Pow(x-1.269686E2,2))"
        },

        // The same polynomial written with the coefficients at the full 12-significant-figure
        // precision the NIST tables publish, which is what a careful user copies.
        {
            "type-K direct, ITS-90, full NIST precision",
            389,
            "-0.176004136860E-01 + 0.389212049750E-01 * x "
            + "+ 0.185587700320E-04 * Pow(x, 2) - 0.994575928740E-07 * Pow(x, 3) "
            + "+ 0.318409457190E-09 * Pow(x, 4) - 0.560728448890E-12 * Pow(x, 5) "
            + "+ 0.560750590590E-15 * Pow(x, 6) - 0.320207200030E-18 * Pow(x, 7) "
            + "+ 0.971511471520E-22 * Pow(x, 8) - 0.121047212750E-25 * Pow(x, 9) "
            + "+ 0.118597600000E+00 * Exp(-0.118343200000E-03 * Pow(x - 0.126968600000E+03, 2))"
        },

        // The realistic maximum, and the reason the new cap is 1,024 rather than 512: the NIST
        // type-K INVERSE function - millivolts to degrees, which is the direction a DAQ channel
        // actually needs - is piecewise over three sub-ranges. Linearising a full-range
        // thermocouple in one scaling box is therefore an if() chain over three polynomials.
        // 639 characters and nesting 3.
        {
            "type-K inverse, ITS-90, all three sub-ranges",
            639,
            "if(x < 0, 0.0000000E0 + 2.5173462E1 * x - 1.1662878E0 * Pow(x, 2) - 1.0833638E0 * "
            + "Pow(x, 3) - 8.9773540E-1 * Pow(x, 4) - 3.7342377E-1 * Pow(x, 5) - 8.6632643E-2 * "
            + "Pow(x, 6) - 1.0450598E-2 * Pow(x, 7) - 5.1920577E-4 * Pow(x, 8), if(x < 20.644, "
            + "0.000000E0 + 2.508355E1 * x + 7.860106E-2 * Pow(x, 2) - 2.503131E-1 * Pow(x, 3) + "
            + "8.315270E-2 * Pow(x, 4) - 1.228034E-2 * Pow(x, 5) + 9.804036E-4 * Pow(x, 6) - "
            + "4.413030E-5 * Pow(x, 7) + 1.057734E-6 * Pow(x, 8) - 1.052755E-8 * Pow(x, 9), "
            + "-1.318058E2 + 4.830222E1 * x - 1.646031E0 * Pow(x, 2) + 5.464731E-2 * Pow(x, 3) - "
            + "9.650715E-4 * Pow(x, 4) + 8.802193E-6 * Pow(x, 5) - 3.110810E-8 * Pow(x, 6)))"
        }
    };

    [Theory]
    [MemberData(nameof(RealThermocoupleCalibrations))]
    public void A_published_thermocouple_calibration_is_accepted(string name, int length, string calibration)
    {
        // The length is asserted rather than commented: it is the whole reason these are here,
        // and a stray edit that shortened one would quietly stop testing the cap.
        Assert.Equal(length, calibration.Length);
        Assert.True(length <= AbstractChannel.MaxScaleExpressionLength,
            $"{name} is {length} characters, past the {AbstractChannel.MaxScaleExpressionLength}-character cap");

        var channel = Scaled(calibration);

        Assert.True(channel.HasValidExpression, $"{name} was refused: {channel.ScaleExpressionError}");
        Assert.NotNull(channel.Expression);

        // And it has to evaluate, not merely parse: 10.0 on a type-K channel is a real reading.
        var scaled = Push(channel, 10.0);
        Assert.True(double.IsFinite(scaled));
        Assert.NotEqual(10.0, scaled);
    }

    [Fact]
    public void The_cap_leaves_room_for_the_longest_calibration_that_can_be_written()
    {
        // The bound above the largest real formula, stated as a fact rather than a comment. The
        // full-range piecewise inverse written with every coefficient at full NIST precision is
        // about 993 characters - the most extreme thing this box can be legitimately asked for -
        // so the cap has to be at least that, and 1,024 is the round number above it.
        Assert.True(AbstractChannel.MaxScaleExpressionLength >= 1024,
            "the full-range type-K inverse at full NIST precision is ~993 characters");
    }

    [Fact]
    public void The_scaling_error_label_shows_the_reason_on_both_heads()
    {
        // The desktop view declares no x:DataType, so its binding resolves by reflection: renaming
        // the property would leave its label blank with a green build. (The mobile view compiles
        // its bindings since #327, but the pair is pinned together so the heads cannot drift.)
        const string desktop = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/ChannelsPanePrototype.axaml";
        const string mobile = "Daqifi.Avalonia/Views/Mobile/ChannelsMobileView.axaml";
        const string binding = "Text=\"{Binding SelectedChannel.ScaleExpressionError}\"";

        BindingFacts.AssertBinds(desktop, binding);
        BindingFacts.AssertBinds(mobile, binding);
        BindingFacts.AssertExposes(typeof(AbstractChannel), nameof(AbstractChannel.ScaleExpressionError));

        // The other half: no head still carries the wording as a literal, which would pin the
        // label to "INVALID EXPRESSION" whatever the reason was. AssertBinds above is the
        // positive control that these two paths are read rather than silently missing.
        Assert.DoesNotContain("Text=\"INVALID EXPRESSION\"", BindingFacts.Source(desktop), StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"INVALID EXPRESSION\"", BindingFacts.Source(mobile), StringComparison.Ordinal);
    }
}
