using System.Buffers.Binary;
using System.Text;
using System.Xml.Linq;
using Avalonia.Platform;
using Daqifi.Avalonia.Services;
using Xunit;

namespace Daqifi.Avalonia.Tests.Services;

/// <summary>
/// The views ask for Consolas for live numbers, and only Windows has it. Elsewhere the digits
/// were proportional, so a changing value jittered. <see cref="AppFonts"/> maps Consolas to a
/// monospace font on the other platforms. Android gets a bundled font (#1228).
/// </summary>
public class AppFontsTests
{
    [Fact]
    public void Windows_KeepsTheRealConsolas() =>
        // Avalonia applies a mapping even when the requested font exists.
        Assert.Null(AppFonts.ConsolasStandIn(isWindows: true, isApple: false, isAndroid: false));

    [Theory]
    [InlineData(true, "Menlo")]
    [InlineData(false, "monospace")]
    public void OtherPlatforms_GetOneMonospaceFamily(bool isApple, string expected)
    {
        var standIn = AppFonts.ConsolasStandIn(isWindows: false, isApple, isAndroid: false);

        Assert.NotNull(standIn);
        Assert.Equal(expected, standIn.Name);
        // A comma-separated list gets a composite key, and Avalonia then drops "monospace"
        // because no font is named "monospace". Only a single name reaches the system alias.
        Assert.Null(standIn.Key);
    }

    /// <summary>
    /// Android's "monospace" alias is Droid Sans Mono, so Android gets the bundled family instead
    /// (#1228). The key makes Avalonia look in the bundled files and not in the system fonts.
    /// </summary>
    [Fact]
    public void Android_GetsTheBundledDejaVuSansMono()
    {
        var standIn = AppFonts.ConsolasStandIn(isWindows: false, isApple: false, isAndroid: true);

        Assert.NotNull(standIn);
        Assert.Equal("DejaVu Sans Mono", standIn.Name);
        Assert.NotNull(standIn.Key);
        Assert.Equal(new Uri("avares://Daqifi.Avalonia/Assets/Fonts"), standIn.Key.Source);
    }

    /// <summary>
    /// A wrong path, a file left out of the AvaloniaResource items or a family name that is not in
    /// the files would not fail anywhere: Android would silently draw the default font. So read the
    /// files from the built assembly at the path that the mapping names.
    /// </summary>
    [Fact]
    public void BundledMono_IsInTheAssemblyAsARegularAndABoldFixedPitchFace()
    {
        var family = AppFonts.ConsolasStandIn(isWindows: false, isApple: false, isAndroid: true)!;
        var loader = new StandardAssetLoader();

        var faces = loader.GetAssets(family.Key!.Source, null)
            .Where(uri => uri.AbsolutePath.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase))
            .Select(uri =>
            {
                using var stream = loader.Open(uri);
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                return Face.Read(copy.ToArray());
            })
            .ToList();

        Assert.All(faces, face =>
        {
            Assert.Equal(family.Name, face.Family);
            Assert.True(face.IsFixedPitch, $"{face.Family} {face.Weight} is not fixed pitch.");
            Assert.Contains("Bitstream", face.License);
        });
        Assert.Equal([400, 700], faces.Select(face => face.Weight).Order());
    }

    /// <summary>The few facts the test needs from an OpenType file.</summary>
    private sealed record Face(string Family, int Weight, bool IsFixedPitch, string License)
    {
        public static Face Read(byte[] font)
        {
            var tables = new Dictionary<string, int>();
            var count = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4));
            for (var i = 0; i < count; i++)
            {
                var record = 12 + i * 16;
                tables[Encoding.ASCII.GetString(font, record, 4)] = (int)BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(record + 8));
            }

            return new Face(
                Name(font, tables["name"], 1),
                BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(tables["OS/2"] + 4)),
                BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(tables["post"] + 12)) != 0,
                Name(font, tables["name"], 13));
        }

        /// <summary>The Windows Unicode (platform 3, encoding 1) string with this name ID.</summary>
        private static string Name(byte[] font, int table, int nameId)
        {
            var count = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(table + 2));
            var strings = table + BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(table + 4));
            for (var i = 0; i < count; i++)
            {
                var record = font.AsSpan(table + 6 + i * 12);
                if (BinaryPrimitives.ReadUInt16BigEndian(record) == 3
                    && BinaryPrimitives.ReadUInt16BigEndian(record[2..]) == 1
                    && BinaryPrimitives.ReadUInt16BigEndian(record[6..]) == nameId)
                {
                    var length = BinaryPrimitives.ReadUInt16BigEndian(record[8..]);
                    var offset = BinaryPrimitives.ReadUInt16BigEndian(record[10..]);
                    return Encoding.BigEndianUnicode.GetString(font, strings + offset, length);
                }
            }

            return string.Empty;
        }
    }

    [Fact]
    public void MonoFontFamilyToken_IsTheSingleNameTheMappingReplaces()
    {
        var tokens = XDocument.Parse(BindingFacts.Source("Daqifi.Avalonia/Daqifi.Desktop/Resources/DesignTokens.axaml"));
        var token = tokens.Descendants()
            .Single(e => e.Name.LocalName == "FontFamily"
                         && e.Attributes().Any(a => a.Name.LocalName == "Key" && a.Value == "MonoFontFamily"));

        Assert.Equal("Consolas", token.Value.Trim());
    }
}
