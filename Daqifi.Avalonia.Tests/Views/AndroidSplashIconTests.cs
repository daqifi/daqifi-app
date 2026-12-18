using System.Buffers.Binary;
using System.IO.Compression;
using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The Android 12+ system splash shows a light DAQIFI wordmark on the dark window colour (#1033).
///
/// <para>
/// Without <c>windowSplashScreenAnimatedIcon</c>, the splash draws the launcher icon foreground. Its
/// near-black lettering is made for the white launcher ground, which the splash does not draw, so the
/// lettering was almost invisible. No capture or device run in CI shows the splash, so these tests
/// name it. The test project does not build the Android head: it reads the resource files.
/// </para>
/// </summary>
public class AndroidSplashIconTests
{
    private const string Resources = "Daqifi.Avalonia.Android/Resources";
    private const string ActivityTheme = "MyTheme.NoActionBar"; // MainActivity's Theme
    private const string BaseTheme = "Base.MyTheme";

    // The splash draws the 108 dp foreground canvas at 288 dp (tools/logo/make_android_splash_icon.py).
    private static readonly (string Density, int Size)[] Densities =
        [("mdpi", 288), ("hdpi", 432), ("xhdpi", 576), ("xxhdpi", 864), ("xxxhdpi", 1152)];

    [Fact]
    public void From_Android_12_the_activity_theme_shows_the_splash_icon_on_the_app_surface()
    {
        var style = Style("values-v31/styles.xml", ActivityTheme);

        Assert.Equal(BaseTheme, style.Attribute("parent")?.Value);
        Assert.Equal("@drawable/splash_icon", Item(style, "windowSplashScreenAnimatedIcon"));
        Assert.Equal("@color/daqifi_surface", Item(style, "windowSplashScreenBackground"));
    }

    /// <summary>
    /// The values-v31 theme replaces the values theme, so the shared items must be on the base theme
    /// that both of them use. Otherwise Android 12+ loses the dark window background (#844).
    /// </summary>
    [Fact]
    public void Both_activity_themes_get_the_dark_window_background_from_the_base_theme()
    {
        Assert.Equal(BaseTheme, Style("values/styles.xml", ActivityTheme).Attribute("parent")?.Value);
        Assert.Equal("@color/daqifi_surface", Item(Style("values/styles.xml", BaseTheme), "windowBackground"));
    }

    [Fact]
    public void Every_density_has_the_splash_icon_at_288_dp()
    {
        foreach (var (density, size) in Densities)
        {
            var (width, height, _) = ReadPng(SplashIcon(density));
            Assert.Equal((size, size), (width, height));
        }
    }

    [Fact]
    public void The_splash_icon_has_no_dark_lettering()
    {
        foreach (var (density, _) in Densities)
        {
            var (dark, light) = InkAboveTheWave(SplashIcon(density));
            Assert.True(dark == 0, $"{density}: {dark} near-black pixels in the logo area");
            Assert.True(light > 0, $"{density}: no light pixels in the logo area, so the wordmark is missing");
        }
    }

    /// <summary>The check above can see the defect: the launcher foreground has the dark lettering.</summary>
    [Fact]
    public void The_launcher_foreground_has_dark_lettering()
    {
        var path = Path.Combine(BindingFacts.RepoRoot(), Resources, "mipmap-xxxhdpi", "ic_launcher_foreground.png");

        Assert.True(InkAboveTheWave(path).Dark > 0);
    }

    private static string SplashIcon(string density) =>
        Path.Combine(BindingFacts.RepoRoot(), Resources, $"drawable-{density}", "splash_icon.png");

    private static XElement Style(string file, string name) =>
        XDocument.Load(Path.Combine(BindingFacts.RepoRoot(), Resources, file))
            .Descendants("style")
            .Single(style => style.Attribute("name")?.Value == name);

    private static string? Item(XElement style, string attribute) =>
        style.Elements("item")
            .SingleOrDefault(item => item.Attribute("name")?.Value == $"android:{attribute}")
            ?.Value.Trim();

    /// <summary>
    /// Counts the opaque near-black and the opaque light pixels above the wave band. The logo is in
    /// rows 0.31 to 0.53 of the canvas and the wave shadow starts at 0.59, so the top 0.56 holds only
    /// the logo: the blue traces mark and the lettering.
    /// </summary>
    private static (int Dark, int Light) InkAboveTheWave(string path)
    {
        var (width, height, rgba) = ReadPng(path);
        int dark = 0, light = 0;
        for (var y = 0; y < height * 0.56; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                if (rgba[i + 3] < 128)
                {
                    continue;
                }

                var max = Math.Max(rgba[i], Math.Max(rgba[i + 1], rgba[i + 2]));
                var min = Math.Min(rgba[i], Math.Min(rgba[i + 1], rgba[i + 2]));
                if (max < 64)
                {
                    dark++;
                }
                else if (min >= 200)
                {
                    light++;
                }
            }
        }

        return (dark, light);
    }

    /// <summary>Decodes an 8-bit RGBA, non-interlaced PNG, the only kind the icon tools write.</summary>
    private static (int Width, int Height, byte[] Rgba) ReadPng(string path)
    {
        var data = File.ReadAllBytes(path);
        int width = 0, height = 0;
        using var idat = new MemoryStream();
        for (var pos = 8; pos < data.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos));
            var kind = data.AsSpan(pos + 4, 4);
            var body = data.AsSpan(pos + 8, length);
            if (kind.SequenceEqual("IHDR"u8))
            {
                width = BinaryPrimitives.ReadInt32BigEndian(body);
                height = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
                Assert.True(body[8] == 8 && body[9] == 6 && body[12] == 0, $"{path} is not 8-bit RGBA non-interlaced");
            }
            else if (kind.SequenceEqual("IDAT"u8))
            {
                idat.Write(body);
            }

            pos += 12 + length;
        }

        idat.Position = 0;
        using var raw = new MemoryStream();
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress))
        {
            zlib.CopyTo(raw);
        }

        var source = raw.ToArray();
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            var filter = source[y * (stride + 1)];
            for (var x = 0; x < stride; x++)
            {
                int a = x >= 4 ? pixels[y * stride + x - 4] : 0;
                int b = y > 0 ? pixels[(y - 1) * stride + x] : 0;
                int c = x >= 4 && y > 0 ? pixels[(y - 1) * stride + x - 4] : 0;
                var predictor = filter switch
                {
                    0 => 0,
                    1 => a,
                    2 => b,
                    3 => (a + b) / 2,
                    4 => Paeth(a, b, c),
                    _ => throw new InvalidDataException($"{path}: PNG filter {filter}"),
                };
                pixels[y * stride + x] = (byte)(source[y * (stride + 1) + 1 + x] + predictor);
            }
        }

        return (width, height, pixels);
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}
