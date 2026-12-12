using System.Diagnostics;
using Daqifi.Avalonia.Views;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>Pins the opt-in phone redraw trace (#1016): off by default, and a correct 1 s summary when on.</summary>
public class RenderCadenceTraceTests
{
    private static long Ms(double ms) => (long)(ms * Stopwatch.Frequency / 1000);

    [Fact]
    public void The_trace_is_off_unless_the_variable_is_1()
    {
        Assert.NotEqual("1", Environment.GetEnvironmentVariable("DAQIFI_RENDER_TRACE"));
        Assert.Null(RenderCadenceTrace.FromEnvironment());
    }

    [Fact]
    public void One_second_of_ticks_gives_one_summary_line()
    {
        var lines = new List<string>();
        var trace = new RenderCadenceTrace(lines.Add);
        var renders = 0;
        // 31 ticks 33.4 ms apart; the budget skips every second tick; each requested redraw renders
        // before the next tick and costs 20 ms.
        for (var i = 0; i <= 30; i++)
        {
            trace.Tick(1_000_000 + Ms(33.4 * i), renders, 20.0);
            if (i % 2 == 1) { trace.Skipped(); continue; }
            trace.Requested();
            renders++;
        }

        var line = Assert.Single(lines);
        Assert.StartsWith("DAQIFI_RENDER_TRACE s=1.00 ticks=31 skipped=15 requested=15 rendered=15 ", line);
        Assert.Contains("tick_p50=33.4 tick_p95=33.4", line);
        Assert.Contains("render_p50=20.0 render_p95=20.0", line);
    }

    [Theory]
    [InlineData(0.5, 5.0)]
    [InlineData(0.95, 10.0)]
    [InlineData(0.0, 1.0)]
    public void Percentiles_are_nearest_rank(double fraction, double expected) =>
        Assert.Equal(expected, RenderCadenceTrace.Percentile([5, 1, 10, 3, 2, 4, 6, 7, 8, 9, 3], fraction));
}
