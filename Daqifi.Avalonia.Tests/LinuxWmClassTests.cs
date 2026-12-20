using System.Text.RegularExpressions;
using Xunit;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// GNOME shows the dock and Alt+Tab icon only from the desktop entry whose StartupWMClass is the
/// window's X11 class (#1233). vpk writes the AppImage's entry with StartupWMClass set to the pack
/// ID, so the class the app sets must be that pack ID. The AppImage workflow checks the packed
/// entry against a running window; this checks the source values, on every platform.
/// </summary>
public class LinuxWmClassTests
{
    private static string WmClassInProgram()
    {
        var match = Regex.Match(
            BindingFacts.Source("Daqifi.Avalonia.Desktop/Program.cs"),
            @"const string LinuxWmClass = ""([^""]+)"";");
        Assert.True(match.Success, "Program.cs no longer declares LinuxWmClass.");
        return match.Groups[1].Value;
    }

    [Theory]
    [InlineData(".github/workflows/linux-appimage.yml")]
    [InlineData(".github/workflows/release.yml")]
    public void WmClass_IsThePackId(string workflow)
    {
        var packId = Regex.Match(BindingFacts.Source(workflow), @"(?m)^\s*PACK_ID:\s*(\S+)\s*$");
        Assert.True(packId.Success, $"{workflow} no longer declares PACK_ID.");
        Assert.Equal(packId.Groups[1].Value, WmClassInProgram());
    }

    [Fact]
    public void Program_SetsTheWmClass() =>
        Assert.Contains(
            ".With(new X11PlatformOptions { WmClass = LinuxWmClass })",
            BindingFacts.Source("Daqifi.Avalonia.Desktop/Program.cs"));
}
