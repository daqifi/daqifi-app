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
    /// <summary>A test class is always public, also a nested one. A helper class in it is not.</summary>
    private static readonly Regex TestClass =
        new(@"^(?<attributes>(?: *\[.*\]\r?\n)*)(?<indent> *)public [\w ]*class (?<name>\w+)", RegexOptions.Multiline);

    [Fact]
    public void Every_test_class_that_starts_the_app_host_is_in_a_collection_that_runs_alone()
    {
        var runAlone = typeof(AppHostCollection).Assembly.GetTypes()
            .Where(type => type.GetCustomAttribute<CollectionDefinitionAttribute>() is { DisableParallelization: true })
            .Select(type => $"[Collection({type.Name}.Name)]")
            // Such a collection can also start the host itself, in its fixture.
            .Append("DisableParallelization = true")
            .ToList();
        var callers = Directory
            .EnumerateFiles(Path.Combine(BindingFacts.RepoRoot(), "Daqifi.Avalonia.Tests"), "*.cs", SearchOption.AllDirectories)
            .Select(path => BindingFacts.CodeOnly(File.ReadAllText(path)))
            .SelectMany(code => Regex.Matches(code, @"\.InitializeMobile\(\)").Select(call => ClassAround(code, call.Index)))
            .ToList();

        Assert.NotEmpty(callers);
        Assert.Empty(callers
            .Where(caller => !runAlone.Any(caller.Groups["attributes"].Value.Contains))
            .Select(caller => caller.Groups["name"].Value)
            .Distinct());
    }

    /// <summary>The last class before the call that no brace with the same indent closes.</summary>
    private static Match ClassAround(string code, int call) => TestClass.Matches(code[..call]).Last(@class =>
        !Regex.IsMatch(code[@class.Index..call], $@"^{@class.Groups["indent"].Value}\}}", RegexOptions.Multiline));
}
