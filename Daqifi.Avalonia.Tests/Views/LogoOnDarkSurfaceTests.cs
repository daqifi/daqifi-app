using System.Buffers.Binary;
using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The desktop logo windows show the light-lettered logo (#854).
///
/// <para>
/// <c>Images/DAQiFi.png</c> has near-black "DAQIFI" lettering. The splash and the migration window
/// draw on the dark <c>Surface</c>, where that lettering cannot be read. Neither window is in the
/// capture sweep, so a dark logo put back on either would show in no baseline; these tests name it.
/// <c>Images/DAQiFi-light.png</c> is made from <c>DAQiFi.png</c> by <c>tools/logo/make_light_logo.py</c>.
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

    [Theory]
    [InlineData("Daqifi.Avalonia/Daqifi.Desktop/View/SplashWindow.axaml")]
    [InlineData("Daqifi.Avalonia/Daqifi.Desktop/View/MigrationStatusWindow.axaml")]
    public void The_logo_window_shows_the_light_lettered_logo(string view)
    {
        var sources = ImageSources(Path.Combine(BindingFacts.RepoRoot(), view));

        Assert.Equal([LightLogo], sources);
    }

    /// <summary>
    /// The app's visual system is dark-only (see <c>Resources/DesignTokens.axaml</c>), so no view has
    /// a light surface for the near-black lettering.
    /// </summary>
    [Fact]
    public void No_view_shows_the_dark_lettered_logo()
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
            if (ImageSources(path).Any(s => s.EndsWith("/Images/DAQiFi.png", StringComparison.OrdinalIgnoreCase)))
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
