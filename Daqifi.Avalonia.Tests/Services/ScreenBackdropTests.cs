using Daqifi.Avalonia.Services;
using Xunit;

namespace Daqifi.Avalonia.Tests.Services;

/// <summary>
/// The arithmetic behind the splash's logo choice. Reading the screen needs a Windows desktop, so
/// <see cref="ScreenBackdrop.MeasureLuminance"/> is checked by eye on Windows.
/// </summary>
public class ScreenBackdropTests
{
    private static byte[] Pixels(params (byte R, byte G, byte B)[] colours) =>
        colours.SelectMany(c => new[] { c.B, c.G, c.R, (byte)255 }).ToArray();

    [Theory]
    [InlineData(0, 0, 0, 0.0)]
    [InlineData(255, 255, 255, 1.0)]
    [InlineData(255, 0, 0, 0.2126)]   // channel order: BGRA, so red is the third byte
    [InlineData(0, 255, 0, 0.7152)]
    [InlineData(0, 0, 255, 0.0722)]
    [InlineData(128, 128, 128, 0.2158605)]  // sRGB mid grey is about a fifth of the light of white
    public void MeanLuminance_OfOneColour_IsItsRelativeLuminance(byte r, byte g, byte b, double expected)
    {
        Assert.Equal(expected, ScreenBackdrop.MeanLuminance(Pixels((r, g, b))), 4);
    }

    [Fact]
    public void MeanLuminance_AveragesThePixels()
    {
        Assert.Equal(0.5, ScreenBackdrop.MeanLuminance(Pixels((0, 0, 0), (255, 255, 255))), 6);
    }

    [Fact]
    public void MeanLuminance_IgnoresAlpha()
    {
        // GDI leaves the alpha byte of a screen copy undefined.
        Assert.Equal(0.0, ScreenBackdrop.MeanLuminance(new byte[] { 0, 0, 0, 0 }));
        Assert.Equal(0.0, ScreenBackdrop.MeanLuminance(new byte[] { 0, 0, 0, 255 }));
    }

    [Fact]
    public void MeanLuminance_RefusesNoPixels()
    {
        Assert.Throws<ArgumentException>(() => ScreenBackdrop.MeanLuminance(new byte[3]));
    }

    [Theory]
    [InlineData(0.0, true)]      // black desktop: light-lettered logo
    [InlineData(0.029, true)]    // a dark Windows desktop, as measured on a workstation
    [InlineData(0.1799, true)]
    [InlineData(0.18, false)]
    [InlineData(0.386, false)]   // half light, half dark: the original logo, outlined by its rim
    [InlineData(1.0, false)]
    public void IsDark_SplitsAtAboutMidGrey(double luminance, bool expected)
    {
        Assert.Equal(expected, ScreenBackdrop.IsDark(luminance));
    }
}
