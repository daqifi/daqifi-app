using Avalonia.Media;
using Daqifi.Desktop.Channel;
using Xunit;

namespace Daqifi.Avalonia.Tests.Channels;

/// <summary>
/// Pins <c>ChannelColorManager.NewColor</c>'s counter. Channels are built on the UI thread and by
/// the SD importer's background work at the same time, so the counter must not lose a claim under
/// contention, and it must not run off the palette when it overflows.
///
/// <para>
/// Each test makes its own manager, so the channels other tests build (which draw from
/// <c>Instance</c>) cannot move its counter.
/// </para>
/// </summary>
public class ChannelColorManagerTests
{
    /// <summary>
    /// The colours come out in palette order and wrap round, starting from the first colour.
    /// </summary>
    [Fact]
    public void New_colours_cycle_through_the_palette_in_order()
    {
        var manager = new ChannelColorManager();
        var length = manager.Brushes.Length;

        for (var i = 0; i < 2 * length; i++)
        {
            Assert.Same(manager.Brushes[i % length], manager.NewColor());
        }
    }

    /// <summary>
    /// Many threads at once: each palette colour is handed out exactly as often as a single thread
    /// would hand it out, and the next colour after them is the first one again — so no claim of
    /// the counter was lost. With a plain <c>++</c> the threads overwrite each other's increments.
    /// </summary>
    [Fact]
    public void Concurrent_callers_lose_no_claim_of_the_counter()
    {
        const int Rounds = 10_000;
        var manager = new ChannelColorManager();
        var length = manager.Brushes.Length;
        var handedOut = new IBrush[Rounds * length];

        Parallel.For(0, handedOut.Length, i => handedOut[i] = manager.NewColor());

        foreach (var brush in manager.Brushes)
        {
            Assert.Equal(Rounds, handedOut.Count(b => ReferenceEquals(b, brush)));
        }
        Assert.Same(manager.Brushes[0], manager.NewColor());
    }

    /// <summary>
    /// Past <c>int.MaxValue</c> calls the counter wraps. It must keep handing out palette colours,
    /// not throw on a negative index.
    /// </summary>
    [Fact]
    public void The_counter_overflowing_still_hands_out_palette_colours()
    {
        var manager = new ChannelColorManager(int.MaxValue - 1);

        for (var i = 0; i < 4; i++)
        {
            Assert.Contains(manager.NewColor(), manager.Brushes);
        }
    }
}
