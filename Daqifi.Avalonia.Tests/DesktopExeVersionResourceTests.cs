using System.Xml.Linq;
using Xunit;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// Windows reads the app name for the firewall prompt and Task Manager from the exe's version
/// resource, which the SDK fills from these desktop-head properties (#874). Without them every
/// field said "Daqifi.Avalonia.Desktop". The exe name itself must stay, because the update, the
/// firewall rules and the data paths find the app by it.
/// </summary>
public class DesktopExeVersionResourceTests
{
    private const string DesktopProject = "Daqifi.Avalonia.Desktop/Daqifi.Avalonia.Desktop.csproj";

    private static string? Property(string name) =>
        XDocument.Parse(BindingFacts.Source(DesktopProject))
            .Descendants("PropertyGroup").Elements(name).SingleOrDefault()?.Value;

    [Theory]
    [InlineData("AssemblyTitle", "DAQiFi")] // FileDescription: the name in the firewall prompt and Task Manager
    [InlineData("Product", "DAQiFi")]
    [InlineData("Company", "DAQiFi, LLC")]
    [InlineData("Copyright", "Copyright © DAQiFi, LLC")]
    public void ExeVersionResource_NamesDaqifi(string property, string expected) =>
        Assert.Equal(expected, Property(property));

    [Fact]
    public void ExeName_StaysTheProjectName() =>
        Assert.Null(Property("AssemblyName"));
}
