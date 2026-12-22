using System.Text.RegularExpressions;
using Daqifi.Avalonia.Services;
using Xunit;

namespace Daqifi.Avalonia.Tests.Services;

/// <summary>A web link that does not open must reach the user, not only the app log (#1417).</summary>
public class WebLinkTests
{
    private const string Address = "https://www.daqifi.com/support";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_answer_of_the_system_says_if_the_link_opened(bool opened)
    {
        string? asked = null;

        Assert.Equal(opened, await WebLink.TryAsync(Address, uri => { asked = uri; return Task.FromResult(opened); }));

        Assert.Equal(Address, asked);
    }

    /// <summary>Windows throws when no program takes the address. In a click handler that ends the app.</summary>
    [Fact]
    public async Task An_error_of_the_system_is_a_link_that_did_not_open() =>
        Assert.False(await WebLink.TryAsync(Address, _ => throw new System.ComponentModel.Win32Exception(1155)));

    /// <summary>
    /// A link that opens in any other way says nothing to the user when it fails. The address of a
    /// <c>HyperlinkButton</c> (<c>NavigateUri</c>) and Avalonia's launcher are such ways.
    /// </summary>
    [Fact]
    public void Every_link_of_the_app_opens_through_WebLink()
    {
        var root = Path.Combine(BindingFacts.RepoRoot(), "Daqifi.Avalonia");
        var others = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".cs", StringComparison.Ordinal) || path.EndsWith(".axaml", StringComparison.Ordinal))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(path => Regex.IsMatch(
                path.EndsWith(".cs", StringComparison.Ordinal) ? BindingFacts.CodeOnly(File.ReadAllText(path)) : File.ReadAllText(path),
                @"\.Launcher\b|LaunchUriAsync|NavigateUri\s*=|ExternalLaunch\.OpenUri"))
            .Select(Path.GetFileName);

        Assert.Equal(["WebLink.cs"], others);
    }
}
