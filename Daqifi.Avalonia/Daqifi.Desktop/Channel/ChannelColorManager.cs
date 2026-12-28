using Avalonia.Media;
using Avalonia.Media.Immutable;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Channel;

public class ChannelColorManager
{
    #region Properties

    /// <summary>
    /// The entry of <see cref="Defaults"/> that digital channel 0 takes. Analog input n takes
    /// entry n, so the 16 analog and 16 digital channels of a Nyquist all have different colours.
    /// </summary>
    internal const int DIGITAL_FIRST_COLOR = 16;

    /// <summary>
    /// The palette, in the order <see cref="ColorFor"/> gives it out: the first 16 for the analog
    /// inputs, then 16 for the digital channels. A device with more than 16 inputs of a type wraps
    /// round. Each one is a Material colour with a contrast of at least 3:1 against the dark
    /// <c>SurfaceRaised</c> (#171A20), where the live plot draws each legend name and value in
    /// the channel colour (#863).
    /// </summary>
    /// <remarks>
    /// Issue #987: the 700- and 500-shade defaults this replaces were too close in CIEDE2000.
    /// AI7 and AI13 were 6.1 apart, and AI0 and DIO1 (two reds) 8.8. The colours here were picked
    /// from the Material swatches by a search for the largest smallest distance:
    /// <list type="bullet">
    /// <item>any two analog defaults are at least 18.1 apart, each at least 4.5:1 on
    /// SurfaceRaised, and AI0 to AI3 stay red, blue, green and orange;</item>
    /// <item>any digital default is at least 11.5 apart from every other default.</item>
    /// </list>
    /// After AI3, each entry is the one farthest from the entries before it, and DIOn is the entry
    /// farthest from AI0 to AIn and DIO0 to DIOn-1, so the channels a user turns on first (AI0
    /// to AI3 with DIO0 to DIO3: at least 18.3 apart) differ most. Yellow A200 (#FFFF00) is not
    /// used: Avalonia writes it as "Yellow", which OxyPlot cannot parse, so its trace was grey.
    /// </remarks>
    private static readonly string[] DefaultOrder =
    [
        // Analog inputs 0 to 15
        MaterialColors.Red400, MaterialColors.Blue600, MaterialColors.Green600, MaterialColors.Orange700,
        MaterialColors.CyanA200, MaterialColors.PurpleA200, MaterialColors.YellowA100, MaterialColors.Cyan700,
        MaterialColors.Pink200, MaterialColors.Green200, MaterialColors.DeepPurple200, MaterialColors.Blue200,
        MaterialColors.LightGreenA400, MaterialColors.DeepOrange200, MaterialColors.Orange200, MaterialColors.Lime700,
        // Digital channels 0 to 15
        MaterialColors.GreenA400, MaterialColors.Yellow600, MaterialColors.Purple400, MaterialColors.Teal200,
        MaterialColors.Teal700, MaterialColors.Brown400, MaterialColors.Pink600, MaterialColors.Indigo400,
        MaterialColors.IndigoA100, MaterialColors.DeepPurpleA200, MaterialColors.DeepPurple300, MaterialColors.DeepOrangeA400,
        MaterialColors.Teal400, MaterialColors.LightGreen400, MaterialColors.LightBlue500, MaterialColors.TealA200,
    ];

    /// <summary>
    /// The one channel palette: every new channel is born with one of these
    /// (<see cref="ColorFor"/>), and the channel settings drawer offers exactly these as its
    /// swatches (<c>ChannelsPaneViewModel.Palette</c>), so the drawer can always mark the
    /// channel's current colour (issue #430), and every colour a user can pick is legible and
    /// far from the others (#987).
    /// </summary>
    // WPF built these with BrushConverter and froze them; Avalonia has no Freezable —
    // ImmutableSolidColorBrush gives the same thread-safe, never-changing brush guarantee.
    public IBrush[] Brushes { get; } =
        [.. DefaultOrder.Select(hex => new ImmutableSolidColorBrush(Color.Parse(hex)))];

    /// <summary>The <see cref="Brushes"/>, in the order <see cref="ColorFor"/> gives them out.</summary>
    internal IReadOnlyList<IBrush> Defaults => Brushes;

    #endregion

    #region Singleton Constructor / Initalization
    private static readonly ChannelColorManager _instance = new();

    private ChannelColorManager() { }

    public static ChannelColorManager Instance => _instance;

    #endregion

    /// <summary>
    /// The default colour of input <paramref name="index"/> of type <paramref name="type"/>: the
    /// same for that input on every device, every connect, the live graph, every recorded session
    /// and every SD import (#863). Upstream's <c>NewColor</c> took the next entry of one counter
    /// for the whole process, so AI0 was red in a live session and blue in the SD import that
    /// followed it. Past the end of <see cref="Defaults"/> the entries wrap round.
    /// </summary>
    public IBrush ColorFor(ChannelType type, int index)
    {
        var entry = (type == ChannelType.Digital ? DIGITAL_FIRST_COLOR : 0) + (long)index;
        var length = Defaults.Count;
        return Defaults[(int)(((entry % length) + length) % length)];
    }
}
