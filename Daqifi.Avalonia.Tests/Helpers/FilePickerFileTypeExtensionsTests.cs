using System.Text.RegularExpressions;
using Avalonia.Platform.Storage;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Xunit;

namespace Daqifi.Avalonia.Tests.Helpers;

/// <summary>
/// The file windows of Linux compare the patterns letter by letter, so <c>*.csv</c> hid
/// <c>DATA.CSV</c> (issue #1312). Windows and macOS keep the patterns that they had.
/// </summary>
public sealed class FilePickerFileTypeExtensionsTests
{
    /// <summary>Compares as the Linux file windows do: case matters, <c>*</c> and <c>[aB]</c> are special.</summary>
    private static bool Shows(IEnumerable<string>? patterns, string fileName) =>
        patterns!.Any(p => Regex.IsMatch(fileName, "^" + p.Replace(".", "\\.").Replace("*", ".*") + "$"));

    [Theory]
    [InlineData("a.csv", true)]
    [InlineData("A.CSV", true)]
    [InlineData("a.Csv", true)]
    [InlineData("a.txt", false)]
    [InlineData("acsv", false)]
    [InlineData("a.csv.bak", false)]
    public void Patterns_show_every_spelling_of_the_extension(string fileName, bool isShown)
    {
        Assert.Equal(isShown, Shows(FilePickerFileTypeExtensions.IgnoringCase(["*.csv"]), fileName));
    }

    [Fact]
    public void The_plain_patterns_stay_first()
    {
        // Avalonia takes the extension of a saved name that has none from the first pattern.
        Assert.Equal(["*.hex", "*.mp4", "*.[hH][eE][xX]", "*.[mM][pP]4"],
            FilePickerFileTypeExtensions.IgnoringCase(["*.hex", "*.mp4"]));
    }

    [Fact]
    public void Only_linux_gets_other_patterns()
    {
        var type = new FilePickerFileType("CSV")
        {
            Patterns = ["*.csv"],
            MimeTypes = ["text/csv"],
            AppleUniformTypeIdentifiers = ["public.comma-separated-values-text"],
        };

        var result = type.IgnoringCase();

        Assert.Equal(!OperatingSystem.IsLinux(), ReferenceEquals(type, result));
        Assert.Equal(OperatingSystem.IsLinux(), Shows(result.Patterns, "DATA.CSV"));
        Assert.Equal("CSV", result.Name);
        Assert.Equal(type.MimeTypes, result.MimeTypes);
        Assert.Equal(type.AppleUniformTypeIdentifiers, result.AppleUniformTypeIdentifiers);
    }

    [Fact]
    public void The_import_and_graph_windows_use_it_and_the_labels_do_not_change()
    {
        var import = SdCardLogFormatInfo.BuildFilePickerFileTypes();
        var graph = Assert.Single(GraphImageSaver.PickerOptions("graph.png").FileTypeChoices!);

        Assert.Equal(OperatingSystem.IsLinux(), Shows(import[0].Patterns, "LOG.BIN"));
        Assert.Equal(OperatingSystem.IsLinux(), Shows(graph.Patterns, "GRAPH.PNG"));
        Assert.All(import, type => Assert.DoesNotContain("[", type.Name, StringComparison.Ordinal));
    }
}
