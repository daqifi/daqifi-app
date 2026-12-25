using System.Text.RegularExpressions;
using Xunit;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// The code for devices, samples, recording and export must not use a view or a view model. The
/// desktop, the phone and the tests use that code with different views, or with none.
/// </summary>
/// <remarks>
/// The library is one assembly, so the compiler permits each of these uses. This reads the source and
/// looks for the name of a type that a view folder declares. A member of a view model that is reached
/// without its type name is not found.
/// </remarks>
public sealed class LayerTests
{
    private const string Library = "Daqifi.Avalonia/Daqifi.Desktop/";

    private static readonly string[] ViewFolders =
        [$"{Library}View/", $"{Library}ViewModels/", $"{Library}MainWindow.axaml.cs", "Daqifi.Avalonia/Views/"];

    private static readonly string[] LowerFolders =
    [
        $"{Library}Channel/", $"{Library}Configuration/", $"{Library}Device/", $"{Library}DiskSpace/",
        $"{Library}Exporter/", $"{Library}Helpers/", $"{Library}Loggers/", $"{Library}Models/",
        "Daqifi.Avalonia/Daqifi.Desktop.Common/",
    ];

    /// <summary>What was there when this test was written. Remove a line when you correct it. Do not add one.</summary>
    private static readonly string[] Known =
    [
        "DatabaseLogger.cs uses MinimapInteractionController",
        "GraphImageSaver.cs uses MainWindow",
        "LoggedSeriesLegendItem.cs uses LegendChannelViewModel",
        "ProfileModels.cs uses FrequencySliderStops",
        "SdCardSessionImporter.cs uses SdCardFailureClassifier",
    ];

    /// <summary>A type that is not inside another type: the declaration starts the line.</summary>
    private static readonly Regex TopLevelType = new(
        @"^(?:(?:public|internal|static|sealed|abstract|partial|readonly|ref) )+(?:class|record struct|record|struct|interface|enum) (\w+)",
        RegexOptions.Multiline);

    [Fact]
    public void Device_and_data_code_uses_no_view_and_no_view_model()
    {
        var views = Code(ViewFolders)
            .SelectMany(file => TopLevelType.Matches(file.Code))
            .Select(match => match.Groups[1].Value)
            .ToHashSet();
        var lower = Code(LowerFolders).ToList();
        // An empty side would pass and check nothing, for example after a folder gets a new name.
        Assert.Contains("DaqifiViewModel", views);
        Assert.Contains("MobileShellViewModel", views);
        Assert.All(LowerFolders, folder => Assert.Contains(lower, file => file.Path.StartsWith(folder, StringComparison.Ordinal)));

        var found = lower
            .SelectMany(file => Regex.Matches(file.Code, @"\b[A-Z]\w+\b")
                .Select(word => word.Value)
                .Where(views.Contains)
                .Distinct()
                .Select(type => $"{Path.GetFileName(file.Path)} uses {type}"))
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(Known, found);
    }

    private static IEnumerable<(string Path, string Code)> Code(string[] foldersOrFiles)
    {
        var root = BindingFacts.RepoRoot();
        foreach (var name in foldersOrFiles)
        {
            var full = Path.Combine(root, name);
            var files = File.Exists(full) ? [full] : Directory.GetFiles(full, "*.cs", SearchOption.AllDirectories);
            foreach (var file in files)
            {
                yield return (Path.GetRelativePath(root, file).Replace('\\', '/'), BindingFacts.CodeOnly(File.ReadAllText(file)));
            }
        }
    }
}
