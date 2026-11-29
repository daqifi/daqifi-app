using Daqifi.Desktop.View;
using Xunit;
using Mode = Daqifi.Desktop.View.MinimapInteractionController.DragMode;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Invariant tests for <see cref="MinimapWindow.Clamp"/>, the arithmetic behind every drag on
/// the logged-data minimap: click outside the selection, pan it, or drag either edge.
///
/// The selection window can be wider than the data (zoom the main plot out past the data and
/// the minimap selection follows the main axis). Before this class existed, each drag branch
/// clamped one edge and then the other, so a window wider than the data came out with its
/// minimum below the data minimum, or its maximum above the data maximum. The randomized
/// tests below use fixed seeds, so a failure always reproduces with the same input.
/// </summary>
public class MinimapWindowTests
{
    private const double MinWidthFraction = 0.005;
    private const int Iterations = 20_000;

    private static readonly Mode[] DragModes = [Mode.Pan, Mode.ResizeLeft, Mode.ResizeRight];

    private sealed record Case(
        Mode Mode, double StartMin, double StartMax, double Delta,
        double FullMin, double FullMax, double Fraction)
    {
        public (double Min, double Max)? Clamp() =>
            MinimapWindow.Clamp(Mode, StartMin, StartMax, Delta, FullMin, FullMax, Fraction);

        public double Tolerance => 1e-9 * Math.Max(1, Math.Max(Math.Abs(FullMin), Math.Abs(FullMax)));
    }

    /// <summary>
    /// A random drag. The start window may be wider than the data, may sit partly or wholly
    /// outside it, and the data range may be empty (one case in 20).
    /// </summary>
    private static Case RandomCase(Random random, Mode mode)
    {
        var fullMin = (random.NextDouble() - 0.5) * 2000;
        var range = random.Next(20) == 0 ? 0 : random.NextDouble() * 1000;
        var fullMax = fullMin + range;

        var width = random.NextDouble() * Math.Max(range, 1) * 2;
        var startMin = fullMin - range + random.NextDouble() * range * 2;
        var delta = (random.NextDouble() - 0.5) * Math.Max(range, 1) * 3;
        var fraction = random.Next(4) == 0 ? random.NextDouble() : MinWidthFraction;

        return new Case(mode, startMin, startMin + width, delta, fullMin, fullMax, fraction);
    }

    private static (double Min, double Max) AssertInBounds(Case c)
    {
        var result = c.Clamp();
        Assert.True(result.HasValue, $"no window for {c}");
        var (min, max) = result.Value;

        Assert.True(double.IsFinite(min) && double.IsFinite(max), $"non-finite ({min}, {max}) for {c}");
        Assert.True(min <= max, $"inverted ({min}, {max}) for {c}");
        Assert.True(min >= c.FullMin && max <= c.FullMax, $"({min}, {max}) is outside [{c.FullMin}, {c.FullMax}] for {c}");
        return (min, max);
    }

    #region Counterexamples to the old two-step clamp

    [Fact]
    public void Pan_of_a_window_wider_than_the_data_yields_exactly_the_data_range()
    {
        // The old code moved the minimum up to 0 (max 20), then the maximum down to 10, which
        // dragged the minimum to -10: a selection starting before the data.
        Assert.Equal((0, 10), MinimapWindow.Clamp(Mode.Pan, -5, 15, 0, 0, 10, MinWidthFraction));
    }

    [Fact]
    public void ResizeLeft_of_a_window_wider_than_the_data_keeps_the_fixed_edge_in_bounds()
    {
        // The old code clamped only the edge being dragged and returned (0, 15).
        Assert.Equal((0, 10), MinimapWindow.Clamp(Mode.ResizeLeft, -5, 15, 3, 0, 10, MinWidthFraction));
    }

    [Fact]
    public void ResizeLeft_near_the_data_minimum_keeps_the_minimum_width()
    {
        // The old code applied the minimum width first, then the bound, and returned
        // (0, 0.01): narrower than the 0.05 minimum.
        var (min, max) = MinimapWindow.Clamp(Mode.ResizeLeft, -1, 0.01, 0.5, 0, 10, MinWidthFraction)!.Value;

        Assert.Equal(0, min);
        Assert.Equal(0.05, max, 12);
    }

    #endregion

    #region Randomized invariants

    [Fact]
    public void Every_drag_stays_within_the_data_range()
    {
        var random = new Random(20261129);
        for (var i = 0; i < Iterations; i++)
        {
            AssertInBounds(RandomCase(random, DragModes[i % DragModes.Length]));
        }
    }

    [Fact]
    public void Pan_preserves_the_width_or_shows_the_whole_range()
    {
        var random = new Random(20261130);
        for (var i = 0; i < Iterations; i++)
        {
            var c = RandomCase(random, Mode.Pan);
            var (min, max) = AssertInBounds(c);
            var width = c.StartMax - c.StartMin;

            if (width < c.FullMax - c.FullMin)
            {
                Assert.True(Math.Abs((max - min) - width) <= c.Tolerance, $"width {max - min}, expected {width} for {c}");
            }
            else
            {
                Assert.Equal((c.FullMin, c.FullMax), (min, max));
            }
        }
    }

    [Fact]
    public void Resize_keeps_at_least_the_minimum_width()
    {
        var random = new Random(20261131);
        for (var i = 0; i < Iterations; i++)
        {
            var c = RandomCase(random, i % 2 == 0 ? Mode.ResizeLeft : Mode.ResizeRight);
            var (min, max) = AssertInBounds(c);
            var minWidth = (c.FullMax - c.FullMin) * c.Fraction;

            Assert.True(max - min >= minWidth - c.Tolerance, $"width {max - min} < minimum {minWidth} for {c}");
        }
    }

    /// <summary>
    /// The clamp this class replaced, copied from <c>MinimapInteractionController</c> before
    /// the fix. Kept only as a reference for the agreement test below.
    /// </summary>
    private static (double Min, double Max) PreFixClamp(Case c)
    {
        var minWidth = (c.FullMax - c.FullMin) * c.Fraction;
        double newMin, newMax;
        switch (c.Mode)
        {
            case Mode.Pan:
                newMin = c.StartMin + c.Delta;
                newMax = c.StartMax + c.Delta;
                if (newMin < c.FullMin) { newMax += c.FullMin - newMin; newMin = c.FullMin; }
                if (newMax > c.FullMax) { newMin -= newMax - c.FullMax; newMax = c.FullMax; }
                return (newMin, newMax);
            case Mode.ResizeLeft:
                newMin = c.StartMin + c.Delta;
                newMax = c.StartMax;
                if (newMin > newMax - minWidth) { newMin = newMax - minWidth; }
                if (newMin < c.FullMin) { newMin = c.FullMin; }
                return (newMin, newMax);
            default:
                newMin = c.StartMin;
                newMax = c.StartMax + c.Delta;
                if (newMax < newMin + minWidth) { newMax = newMin + minWidth; }
                if (newMax > c.FullMax) { newMax = c.FullMax; }
                return (newMin, newMax);
        }
    }

    [Fact]
    public void A_window_that_starts_inside_the_data_moves_exactly_as_before()
    {
        // The fix changes only what happens to a window that starts wider than the data, or
        // outside it. A window that starts inside it, at least the minimum width wide, must
        // get the same answer as the old code (to rounding).
        var random = new Random(20261132);
        for (var i = 0; i < Iterations; i++)
        {
            var fullMin = (random.NextDouble() - 0.5) * 2000;
            var range = 1e-3 + random.NextDouble() * 1000;
            var fullMax = fullMin + range;
            var minWidth = range * MinWidthFraction;
            var startMin = fullMin + random.NextDouble() * (range - minWidth);
            var width = minWidth + random.NextDouble() * (fullMax - startMin - minWidth);
            var delta = (random.NextDouble() - 0.5) * range * 3;
            var c = new Case(DragModes[i % DragModes.Length], startMin, startMin + width, delta,
                fullMin, fullMax, MinWidthFraction);

            var (min, max) = AssertInBounds(c);
            var (oldMin, oldMax) = PreFixClamp(c);

            Assert.True(Math.Abs(min - oldMin) <= c.Tolerance && Math.Abs(max - oldMax) <= c.Tolerance,
                $"({min}, {max}) differs from the old ({oldMin}, {oldMax}) for {c}");
        }
    }

    #endregion

    #region Degenerate and non-finite inputs

    [Fact]
    public void An_inverted_start_window_is_read_the_right_way_round()
    {
        Assert.Equal((5, 7), MinimapWindow.Clamp(Mode.Pan, 6, 4, 1, 0, 10, MinWidthFraction));
    }

    [Theory]
    [InlineData(Mode.Pan)]
    [InlineData(Mode.ResizeLeft)]
    [InlineData(Mode.ResizeRight)]
    public void An_empty_data_range_collapses_the_window_onto_it(Mode mode)
    {
        Assert.Equal((5, 5), MinimapWindow.Clamp(mode, 2, 9, 1, 5, 5, MinWidthFraction));
    }

    public static TheoryData<double, double, double, double, double> NonFiniteInputs()
    {
        var data = new TheoryData<double, double, double, double, double>();
        double[] specials = [double.NaN, double.PositiveInfinity, double.NegativeInfinity];
        foreach (var special in specials)
        {
            // Replace each of startMin, startMax, delta, fullMin, fullMax in turn.
            data.Add(special, 6, 1, 0, 10);
            data.Add(4, special, 1, 0, 10);
            data.Add(4, 6, special, 0, 10);
            data.Add(4, 6, 1, special, 10);
            data.Add(4, 6, 1, 0, special);
        }

        data.Add(4, 6, 1, 10, 0); // inverted data range
        return data;
    }

    [Theory]
    [MemberData(nameof(NonFiniteInputs))]
    public void Non_finite_input_yields_no_window_or_a_valid_one(
        double startMin, double startMax, double delta, double fullMin, double fullMax)
    {
        foreach (var mode in DragModes)
        {
            var result = MinimapWindow.Clamp(mode, startMin, startMax, delta, fullMin, fullMax, MinWidthFraction);
            if (result is not { } window)
            {
                continue;
            }

            Assert.True(double.IsFinite(window.Min) && double.IsFinite(window.Max), $"{mode}: {window}");
            Assert.True(window.Min <= window.Max, $"{mode}: {window}");
            Assert.True(window.Min >= fullMin && window.Max <= fullMax, $"{mode}: {window}");
        }
    }

    [Fact]
    public void None_is_not_a_drag()
    {
        Assert.Null(MinimapWindow.Clamp(Mode.None, 4, 6, 1, 0, 10, MinWidthFraction));
    }

    #endregion
}
