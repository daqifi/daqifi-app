using System.Xml.Linq;
using Avalonia.Media;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Channel;
using Xunit;
using AnalogChannel = Daqifi.Desktop.Channel.AnalogChannel;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;
using CoreDigitalChannel = Daqifi.Core.Channel.DigitalChannel;
using DigitalChannel = Daqifi.Desktop.Channel.DigitalChannel;

namespace Daqifi.Avalonia.Tests.Channels;

/// <summary>
/// Issue #863: a channel's default colour is a function of its input, not of how many channels the
/// app built before it.
///
/// <para>
/// <c>ChannelColorManager.NewColor</c> handed out the next palette entry from one counter for the
/// whole process. So AI0 was red in a live session and blue in the SD import that followed it, and
/// a second connect in one app run gave AI0 a new colour again.
/// </para>
/// </summary>
public class ChannelColorManagerTests
{
    private static readonly ChannelColorManager Manager = ChannelColorManager.Instance;

    /// <summary>
    /// The 16 analog and 16 digital channels of a Nyquist all have different colours (review of
    /// #868: with a shared colour, AI0 and DIO11 were two red lines with two red legend swatches),
    /// and the drawer's palette starts with the 16 analog defaults in channel order (#987).
    /// </summary>
    [Fact]
    public void All_32_channels_of_a_Nyquist_have_different_colours()
    {
        var device = new RecordingStreamingDevice();
        var analog = Enumerable.Range(0, 16)
            .Select(i => new AnalogChannel(device, new CoreAnalogChannel(i)).ChannelColorBrush)
            .ToArray();
        var digital = Enumerable.Range(0, 16)
            .Select(i => new DigitalChannel(device, new CoreDigitalChannel(i)).ChannelColorBrush)
            .ToArray();

        Assert.Equal(32, analog.Concat(digital).Distinct().Count());
        Assert.Equal(Manager.Brushes[..16], analog);
        Assert.All(analog.Concat(digital), brush => Assert.Contains(brush, Manager.Brushes));
    }

    /// <summary>
    /// Issue #987: with 16 analog inputs on, AI1, AI7 and AI13 were three blues, AI0, AI6 and AI8
    /// reds and pinks, and AI2 and AI9 two greens. The closest pair of the 700-shade defaults was
    /// 6.1 apart in CIEDE2000 (AI7 and AI13). Every pair of analog defaults must now be at least
    /// <see cref="MinAnalogDistance"/> apart, so a user can tell any two traces and legend entries
    /// apart at a glance.
    /// </summary>
    [Fact]
    public void Every_two_analog_defaults_are_far_apart()
    {
        var colours = AnalogDefaults();

        var closest = (from i in Enumerable.Range(0, colours.Length)
                       from j in Enumerable.Range(i + 1, colours.Length - i - 1)
                       select (i, j, distance: DeltaE2000(colours[i], colours[j])))
            .MinBy(p => p.distance);

        Assert.True(closest.distance >= MinAnalogDistance,
            $"AI{closest.i} {colours[closest.i]} and AI{closest.j} {colours[closest.j]} are only " +
            $"{closest.distance:F1} apart (CIEDE2000)");
    }

    /// <summary>
    /// Issue #987 shows a session with AI0 and DIO1 on. A user turns on the first channels of each
    /// kind first, so the first <see cref="MixedPrefix"/> analog and digital defaults together must
    /// be as far apart as the analog set (review of #1000: with the digital order of #863, AI0 and
    /// DIO1 were 4.9 apart and AI2 and DIO2 4.6).
    /// </summary>
    [Fact]
    public void The_first_analog_and_digital_defaults_are_far_apart_together()
    {
        var colours = Enumerable.Range(0, MixedPrefix)
            .Select(i => ($"AI{i}", Manager.ColorFor(ChannelType.Analog, i)))
            .Concat(Enumerable.Range(0, MixedPrefix).Select(i => ($"DIO{i}", Manager.ColorFor(ChannelType.Digital, i))))
            .Select(c => (name: c.Item1, colour: Assert.IsAssignableFrom<ISolidColorBrush>(c.Item2).Color))
            .ToArray();

        var closest = (from i in Enumerable.Range(0, colours.Length)
                       from j in Enumerable.Range(i + 1, colours.Length - i - 1)
                       select (a: colours[i], b: colours[j], distance: DeltaE2000(colours[i].colour, colours[j].colour)))
            .MinBy(p => p.distance);

        Assert.True(closest.distance >= MinAnalogDistance,
            $"{closest.a.name} {closest.a.colour} and {closest.b.name} {closest.b.colour} are only " +
            $"{closest.distance:F1} apart (CIEDE2000)");
    }

    /// <summary>
    /// Issue #987, QA round 2: a common setup shows analog and digital channels together, and the
    /// old defaults made near pairs across the two kinds (AI0 / DIO1 two reds 8.8 apart, AI2 /
    /// DIO2 two greens 10.6, AI3 / DIO3 two oranges 8.7). Every digital default must be at least
    /// <see cref="MinDigitalDistance"/> from every other default, analog or digital.
    /// </summary>
    [Fact]
    public void Every_digital_default_is_far_from_every_other_default()
    {
        var all = Enumerable.Range(0, 16)
            .Select(i => (name: $"AI{i}", colour: Colour(Manager.ColorFor(ChannelType.Analog, i))))
            .Concat(Enumerable.Range(0, 16).Select(i => (name: $"DIO{i}", colour: Colour(Manager.ColorFor(ChannelType.Digital, i)))))
            .ToArray();

        var closest = (from i in Enumerable.Range(16, 16)
                       from j in Enumerable.Range(0, 32)
                       where j < 16 || j > i
                       select (a: all[i], b: all[j], distance: DeltaE2000(all[i].colour, all[j].colour)))
            .MinBy(p => p.distance);

        Assert.True(closest.distance >= MinDigitalDistance,
            $"{closest.a.name} {closest.a.colour} and {closest.b.name} {closest.b.colour} are only " +
            $"{closest.distance:F1} apart (CIEDE2000)");
    }

    /// <summary>
    /// Issue #987: the analog defaults must be legible on every surface of every theme dictionary
    /// in <c>DesignTokens.axaml</c>, read from the file so a new theme or a changed token is
    /// checked too: at least 3:1 (WCAG 2 non-text contrast) on every <c>Surface*</c> token, for
    /// the trace and the swatch, and at least 4.5:1 (WCAG 2 AA text) on <c>SurfaceRaised</c>,
    /// where the live plot draws each legend name and value in the channel colour.
    /// </summary>
    [Fact]
    public void Every_analog_default_is_legible_on_every_surface_of_every_theme()
    {
        var themes = SurfaceTokens();
        Assert.NotEmpty(themes);

        foreach (var (theme, surfaces) in themes)
        {
            Assert.Contains("SurfaceRaised", surfaces.Keys);
            foreach (var (i, colour) in AnalogDefaults().Index())
            {
                foreach (var (key, surface) in surfaces)
                {
                    var needed = key == "SurfaceRaised" ? 4.5 : 3.0;
                    Assert.True(Contrast(colour, surface) >= needed,
                        $"AI{i} {colour} on {theme} {key} {surface}: {Contrast(colour, surface):F2}:1, needs {needed}:1");
                }
            }
        }
    }

    /// <summary>
    /// Every palette colour reaches the plot as itself. A sample carries its channel's colour as
    /// text (<c>DataSample.FormatColor</c>), and Avalonia writes a colour that has a name as the
    /// name: #FFFF00 is "Yellow". OxyPlot cannot parse a name, so the plot drew that channel in the
    /// grey fallback while its legend swatch was yellow (found on the #987 capture).
    /// </summary>
    [Fact]
    public void Every_palette_colour_reaches_the_plot_unchanged()
    {
        foreach (var brush in Manager.Brushes)
        {
            var colour = Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;
            var text = DataSample.FormatColor(brush);

            Assert.Equal(
                OxyPlot.OxyColor.FromArgb(colour.A, colour.R, colour.G, colour.B),
                Daqifi.Desktop.Logger.ChannelSeriesColor.ParseOrFallback(text));
        }
    }

    /// <summary>
    /// The distance the palette test relies on is right: the reference pairs of Sharma, Wu and
    /// Dalal (2005), "The CIEDE2000 color-difference formula", Table 1, to four decimal places.
    /// </summary>
    [Theory]
    [InlineData(50, 2.6772, -79.7751, 50, 0, -82.7485, 2.0425)]
    [InlineData(50, 0, 0, 50, -1, 2, 2.3669)]
    [InlineData(50, 2.5, 0, 73, 25, -18, 27.1492)]
    [InlineData(60.2574, -34.0099, 36.2677, 60.4626, -34.1751, 39.4387, 1.2644)]
    [InlineData(22.7233, 20.0904, -46.6940, 23.0331, 14.9730, -42.5619, 2.0373)]
    public void DeltaE2000_matches_the_published_reference_pairs(
        double l1, double a1, double b1, double l2, double a2, double b2, double expected) =>
        Assert.Equal(expected, DeltaE2000((l1, a1, b1), (l2, a2, b2)), 4);

    /// <summary>
    /// The A16 retest on #863: the live plot draws each legend name and value in the channel
    /// colour on the dark <c>SurfaceRaised</c> card, and the dark purples, indigos and greys were
    /// hard to read there. Every colour a channel can be born with must have a contrast of at
    /// least 3:1 against it (WCAG 2 relative luminance).
    /// </summary>
    [Fact]
    public void Every_default_colour_is_legible_on_the_dark_card()
    {
        var surfaceRaised = Color.Parse("#171A20"); // DesignTokens.axaml, both themes

        foreach (var type in new[] { ChannelType.Analog, ChannelType.Digital })
        {
            for (var i = 0; i < 64; i++)
            {
                var colour = Assert.IsAssignableFrom<ISolidColorBrush>(Manager.ColorFor(type, i)).Color;
                Assert.True(Contrast(colour, surfaceRaised) >= 3.0,
                    $"{type} {i}: {colour} has {Contrast(colour, surfaceRaised):F2}:1");
            }
        }
    }

    /// <summary>
    /// The issue's first check: channels of two devices built in any order, with other channels
    /// built between them, give AI0 the same colour each time. Against the counter each new AI0
    /// took the next entry.
    /// </summary>
    [Fact]
    public void AI0_has_one_colour_on_every_device_and_in_any_build_order()
    {
        var first = new RecordingStreamingDevice("SN-1");
        var second = new RecordingStreamingDevice("SN-2");

        var ai0First = new AnalogChannel(first, new CoreAnalogChannel(0)).ChannelColorBrush;
        _ = new DigitalChannel(second, new CoreDigitalChannel(7));
        _ = new AnalogChannel(second, new CoreAnalogChannel(3));
        var ai0Second = new AnalogChannel(second, new CoreAnalogChannel(0)).ChannelColorBrush;

        Assert.Same(ai0First, ai0Second);
        Assert.Same(Manager.Brushes[0], ai0First);
    }

    /// <summary>
    /// The issue's second check: a reconnect builds new channel objects, and they must have the
    /// colours of the first connect.
    /// </summary>
    [Fact]
    public void A_reconnect_gives_every_channel_the_colour_of_the_first_connect()
    {
        var device = new RecordingStreamingDevice();

        IChannel[] Connect() =>
        [
            .. Enumerable.Range(0, 16).Select(i => (IChannel)new AnalogChannel(device, new CoreAnalogChannel(i))),
            .. Enumerable.Range(0, 16).Select(i => (IChannel)new DigitalChannel(device, new CoreDigitalChannel(i))),
        ];

        var firstConnect = Connect().Select(c => c.ChannelColorBrush).ToArray();
        var reconnect = Connect().Select(c => c.ChannelColorBrush).ToArray();

        Assert.Equal(firstConnect, reconnect);
    }

    /// <summary>
    /// Past the end of the palette the entries wrap round, and an index Core should never give
    /// (negative, or near <c>int.MaxValue</c>) still gets a palette colour instead of throwing.
    /// </summary>
    [Theory]
    [InlineData(ChannelType.Analog, -1)]
    [InlineData(ChannelType.Analog, int.MinValue)]
    [InlineData(ChannelType.Analog, int.MaxValue)]
    [InlineData(ChannelType.Digital, int.MaxValue)]
    [InlineData(ChannelType.Digital, -17)]
    public void Any_index_gets_a_palette_colour(ChannelType type, int index) =>
        Assert.Contains(Manager.ColorFor(type, index), Manager.Brushes);

    /// <summary>One length of the default colours further on is the same colour again.</summary>
    [Fact]
    public void Indices_past_the_default_colours_wrap_round()
    {
        var length = Manager.Defaults.Count;

        Assert.Same(Manager.ColorFor(ChannelType.Analog, 0), Manager.ColorFor(ChannelType.Analog, length));
        Assert.Same(
            Manager.ColorFor(ChannelType.Digital, 5),
            Manager.ColorFor(ChannelType.Digital, 5 + length));
    }

    /// <summary>
    /// The smallest CIEDE2000 distance allowed between two analog defaults. The palette's closest
    /// pair is 18.8 apart; a distance near 2 is the threshold of a just-noticeable difference on
    /// two large patches, and thin plot lines need far more.
    /// </summary>
    private const double MinAnalogDistance = 18;

    /// <summary>How many of the first analog and of the first digital channels must be apart
    /// together: AI0 to AI3 with DIO0 to DIO3 (18.3 apart at the closest).</summary>
    private const int MixedPrefix = 4;

    /// <summary>
    /// The smallest CIEDE2000 distance allowed between a digital default and any other default.
    /// 32 colours that are all legible on a dark card cannot all be 18 apart; the palette's
    /// closest pair with a digital entry is 11.5 apart, against 4.6 before #987.
    /// </summary>
    private const double MinDigitalDistance = 11;

    private static Color Colour(IBrush brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    private const string AvaloniaNamespace = "https://github.com/avaloniaui";

    private static Color[] AnalogDefaults() =>
    [
        .. Enumerable.Range(0, 16)
            .Select(i => Assert.IsAssignableFrom<ISolidColorBrush>(Manager.ColorFor(ChannelType.Analog, i)).Color)
    ];

    /// <summary>Every <c>Surface*</c> token of every theme dictionary in DesignTokens.axaml.</summary>
    private static Dictionary<string, Dictionary<string, Color>> SurfaceTokens()
    {
        var xaml = XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml");
        var path = Path.Combine(BindingFacts.RepoRoot(), "Daqifi.Avalonia", "Daqifi.Desktop", "Resources", "DesignTokens.axaml");
        var themes = XDocument.Load(path)
            .Descendants(XName.Get("ResourceDictionary.ThemeDictionaries", AvaloniaNamespace))
            .Elements(XName.Get("ResourceDictionary", AvaloniaNamespace));

        return themes.ToDictionary(
            theme => theme.Attribute(xaml)!.Value,
            theme => theme.Elements(XName.Get("SolidColorBrush", AvaloniaNamespace))
                .Where(b => b.Attribute(xaml)!.Value.StartsWith("Surface", StringComparison.Ordinal))
                .ToDictionary(b => b.Attribute(xaml)!.Value, b => Color.Parse(b.Attribute("Color")!.Value)));
    }

    /// <summary>CIEDE2000 between two sRGB colours, through CIELAB with the D65 white point.</summary>
    private static double DeltaE2000(Color a, Color b) => DeltaE2000(Lab(a), Lab(b));

    private static (double L, double A, double B) Lab(Color c)
    {
        static double Linear(byte v)
        {
            var s = v / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        static double F(double t) => t > 216.0 / 24389 ? Math.Cbrt(t) : (24389.0 / 27 * t + 16) / 116;

        var (r, g, b) = (Linear(c.R), Linear(c.G), Linear(c.B));
        var x = F((0.4124 * r + 0.3576 * g + 0.1805 * b) / 0.95047);
        var y = F(0.2126 * r + 0.7152 * g + 0.0722 * b);
        var z = F((0.0193 * r + 0.1192 * g + 0.9505 * b) / 1.08883);
        return (116 * y - 16, 500 * (x - y), 200 * (y - z));
    }

    /// <summary>The CIEDE2000 formula, as Sharma, Wu and Dalal (2005) give it.</summary>
    private static double DeltaE2000((double L, double A, double B) p, (double L, double A, double B) q)
    {
        static double Rad(double degrees) => degrees * Math.PI / 180;
        static double Deg(double radians) => radians * 180 / Math.PI;
        static double Pow7(double v) => Math.Pow(v, 7);

        var cBar = (Math.Sqrt(p.A * p.A + p.B * p.B) + Math.Sqrt(q.A * q.A + q.B * q.B)) / 2;
        var g = 0.5 * (1 - Math.Sqrt(Pow7(cBar) / (Pow7(cBar) + Pow7(25))));
        var (a1, a2) = ((1 + g) * p.A, (1 + g) * q.A);
        var (c1, c2) = (Math.Sqrt(a1 * a1 + p.B * p.B), Math.Sqrt(a2 * a2 + q.B * q.B));
        var h1 = c1 == 0 ? 0 : (Deg(Math.Atan2(p.B, a1)) + 360) % 360;
        var h2 = c2 == 0 ? 0 : (Deg(Math.Atan2(q.B, a2)) + 360) % 360;

        var dh = c1 * c2 == 0 ? 0 : h2 - h1 > 180 ? h2 - h1 - 360 : h2 - h1 < -180 ? h2 - h1 + 360 : h2 - h1;
        var dL = q.L - p.L;
        var dC = c2 - c1;
        var dH = 2 * Math.Sqrt(c1 * c2) * Math.Sin(Rad(dh / 2));

        var lBar = (p.L + q.L) / 2;
        var cBarPrime = (c1 + c2) / 2;
        var hBar = c1 * c2 == 0 ? h1 + h2
            : Math.Abs(h1 - h2) <= 180 ? (h1 + h2) / 2
            : h1 + h2 < 360 ? (h1 + h2 + 360) / 2 : (h1 + h2 - 360) / 2;

        var t = 1 - 0.17 * Math.Cos(Rad(hBar - 30)) + 0.24 * Math.Cos(Rad(2 * hBar))
                + 0.32 * Math.Cos(Rad(3 * hBar + 6)) - 0.20 * Math.Cos(Rad(4 * hBar - 63));
        var dTheta = 30 * Math.Exp(-Math.Pow((hBar - 275) / 25, 2));
        var rC = 2 * Math.Sqrt(Pow7(cBarPrime) / (Pow7(cBarPrime) + Pow7(25)));
        var sL = 1 + 0.015 * Math.Pow(lBar - 50, 2) / Math.Sqrt(20 + Math.Pow(lBar - 50, 2));
        var sC = 1 + 0.045 * cBarPrime;
        var sH = 1 + 0.015 * cBarPrime * t;
        var rT = -Math.Sin(Rad(2 * dTheta)) * rC;

        return Math.Sqrt(Math.Pow(dL / sL, 2) + Math.Pow(dC / sC, 2) + Math.Pow(dH / sH, 2)
                         + rT * (dC / sC) * (dH / sH));
    }

    private static double Contrast(Color a, Color b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Luminance(Color c)
    {
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }
}
