namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// The stops of the device drawer's FREQUENCY slider (issue #773): 1, 2, 5, 10, 20, 50, 100, 200,
/// 500, 1k, 2k, 5k, 10k Hz, then the device's own maximum.
/// </summary>
/// <remarks>
/// The slider was linear from 1 Hz to the device maximum, 22000 Hz on a Nyquist 1, so each pixel
/// was about 77 Hz and 10, 100 and 1000 Hz were in its first few pixels. One slider position per
/// stop puts each common rate one step from its neighbours. The number box beside the slider still
/// takes any rate the device accepts.
/// </remarks>
// Downstream-only: no upstream counterpart.
internal static class FrequencySliderStops
{
    private static readonly int[] Standard = [1, 2, 5, 10, 20, 50, 100, 200, 500, 1000, 2000, 5000, 10000];

    /// <summary>
    /// The stops for a device whose maximum is <paramref name="maxHz"/>: each standard stop below
    /// it, then the maximum itself, so the top of the slider is the top of the device's range.
    /// </summary>
    public static int[] For(int maxHz)
    {
        var max = Math.Max(1, maxHz);
        return [.. Standard.Where(stop => stop < max), max];
    }

    /// <summary>The rate at slider <paramref name="position"/>, held to the ends of the slider.</summary>
    public static int RateAt(int position, int[] stops) => stops[Math.Clamp(position, 0, stops.Length - 1)];

    /// <summary>
    /// The slider position that shows <paramref name="rateHz"/>: the stop nearest to it on a log
    /// scale, so a typed rate between two stops (150 Hz) puts the thumb at the closer one (200 Hz).
    /// </summary>
    public static int PositionOf(int rateHz, int[] stops)
    {
        var target = Math.Log(Math.Max(1, rateHz));
        var nearest = 0;
        for (var i = 1; i < stops.Length; i++)
        {
            if (Math.Abs(Math.Log(stops[i]) - target) < Math.Abs(Math.Log(stops[nearest]) - target))
            {
                nearest = i;
            }
        }

        return nearest;
    }
}
