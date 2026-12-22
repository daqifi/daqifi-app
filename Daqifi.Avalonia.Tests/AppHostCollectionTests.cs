using System.Reflection;
using System.Text.RegularExpressions;
using Daqifi.Avalonia.Tests.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// <c>App.InitializeMobile()</c> sets a static container and has no lock, so a test class that calls
/// it must not run in parallel. See <see cref="AppHostCollection"/>.
/// </summary>
public sealed class AppHostCollectionTests
{
    [Fact]
    public void Every_test_class_that_starts_the_app_host_is_in_a_collection_that_runs_alone()
    {
        var runAlone = typeof(AppHostCollection).Assembly.GetTypes()
            .Where(type => type.GetCustomAttribute<CollectionDefinitionAttribute>() is { DisableParallelization: true })
            .Select(type => type.Name);
        var members = new Regex($@"\[Collection\(({string.Join('|', runAlone)})\.Name\)\]");
        var callers = Directory
            .EnumerateFiles(Path.Combine(BindingFacts.RepoRoot(), "Daqifi.Avalonia.Tests"), "*.cs", SearchOption.AllDirectories)
            .Select(path => (Name: Path.GetFileName(path), Code: BindingFacts.CodeOnly(File.ReadAllText(path))))
            .Where(file => file.Code.Contains(".InitializeMobile()", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(callers);
        Assert.Empty(callers.Where(file => !members.IsMatch(file.Code)).Select(file => file.Name));
    }
}
