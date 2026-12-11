using System.Buffers.Binary;
using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Each desktop logo window shows a logo that reads on what is behind it (#854).
///
/// <para>
/// <c>Images/DAQiFi.png</c> has near-black "DAQIFI" lettering. The migration window draws on the dark
/// <c>Surface</c>, where that lettering cannot be read, so it shows <c>Images/DAQiFi-light.png</c>
/// (made from <c>DAQiFi.png</c> by <c>tools/logo/make_light_logo.py</c>). The splash is transparent
/// and draws over the user's wallpaper: it keeps the original logo, and a soft light outline gives
/// the lettering its edge on a dark wallpaper. 4.0.2 put the splash on a solid panel; the owner
/// asked for the outlined floating logo back. Neither window is in the capture sweep, so a change
/// to either would show in no baseline; these tests name it.
/// </para>
///
/// <para>
/// Parsed, not searched, for the same reason as <see cref="ConverterRegistrationTests"/>: the comments
/// in these files name the image they explain.
/// </para>
/// </summary>
public class LogoOnDarkSurfaceTests
{
    private const string AvaloniaNamespace = "https://github.com/avaloniaui";
    private const string ImagesDirectory = "Daqifi.Avalonia/Daqifi.Desktop/Images";
    private const string LightLogo = "avares://Daqifi.Avalonia/Daqifi.Desktop/Images/DAQiFi-light.png";
    private const string DarkLogo = "avares://Daqifi.Avalonia/Daqifi.Desktop/Images/DAQiFi.png";
    private const string SplashView = "Daqifi.Avalonia/Daqifi.Desktop/View/SplashWindow.axaml";

    [Fact]
    public void The_migration_window_shows_the_light_lettered_logo()
    {
        var sources = ImageSources(Path.Combine(BindingFacts.RepoRoot(), "Daqifi.Avalonia/Daqifi.Desktop/View/MigrationStatusWindow.axaml"));

        Assert.Equal([LightLogo], sources);
    }

    /// <summary>
    /// The splash is the logo alone over the wallpaper, as upstream's WPF splash: a transparent
    /// window, no panel, and a light drop shadow that outlines the near-black lettering.
    /// </summary>
    [Fact]
    public void The_splash_floats_the_outlined_logo_over_the_desktop()
    {
        var document = XDocument.Load(Path.Combine(BindingFacts.RepoRoot(), SplashView));
        var window = document.Root!;
        var image = Assert.Single(window.Elements());

        Assert.Equal("Transparent", window.Attribute("Background")?.Value);
        Assert.Equal(XName.Get("Image", AvaloniaNamespace), image.Name);
        Assert.Equal(DarkLogo, image.Attribute("Source")?.Value);

        var shadow = Assert.Single(image.Descendants(XName.Get("DropShadowEffect", AvaloniaNamespace)));
        Assert.Equal("#5A6068", shadow.Attribute("Color")?.Value);
        Assert.Equal("12", shadow.Attribute("BlurRadius")?.Value);
    }

    /// <summary>
    /// The app's visual system is dark-only (see <c>Resources/DesignTokens.axaml</c>), so no view has
    /// a light surface for the near-black lettering. Only the splash, which draws over the wallpaper
    /// with its own outline, shows it.
    /// </summary>
    [Fact]
    public void Only_the_splash_shows_the_dark_lettered_logo()
    {
        var root = BindingFacts.RepoRoot();
        var offenders = new List<string>();
        var fileCount = 0;

        foreach (var path in Directory.EnumerateFiles(Path.Combine(root, "Daqifi.Avalonia"), "*.axaml", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal))
            {
                continue;
            }

            fileCount++;
            if (relative != SplashView && ImageSources(path).Any(s => s.EndsWith("/Images/DAQiFi.png", StringComparison.OrdinalIgnoreCase)))
            {
                offenders.Add(relative);
            }
        }

        Assert.True(fileCount > 0, "no .axaml files were found, so nothing was checked");
        Assert.Empty(offenders);
    }

    /// <summary>
    /// The windows size the logo by the original image's proportions, so the variant must keep them.
    /// </summary>
    [Fact]
    public void The_light_logo_has_the_original_logo_dimensions()
    {
        var images = Path.Combine(BindingFacts.RepoRoot(), ImagesDirectory);

        Assert.Equal(PngSize(Path.Combine(images, "DAQiFi.png")), PngSize(Path.Combine(images, "DAQiFi-light.png")));
    }

    private static List<string> ImageSources(string path) =>
        XDocument.Load(path)
            .Descendants(XName.Get("Image", AvaloniaNamespace))
            .Select(image => image.Attribute("Source")?.Value)
            .OfType<string>()
            .ToList();

    /// <summary>The width and height from a PNG's IHDR chunk, which always starts at byte 16.</summary>
    private static (int Width, int Height) PngSize(string path)
    {
        var header = File.ReadAllBytes(path).AsSpan(0, 24);
        Assert.True(header[12..16].SequenceEqual("IHDR"u8), $"{path} is not a PNG");
        return (BinaryPrimitives.ReadInt32BigEndian(header[16..20]), BinaryPrimitives.ReadInt32BigEndian(header[20..24]));
    }
}
