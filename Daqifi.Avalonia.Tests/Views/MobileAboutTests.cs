using System.Text.Json;
using System.Text.RegularExpressions;
using Daqifi.Avalonia.Views.Mobile;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The phone's Settings > ABOUT section and its Open-source licenses page (#1004). This project
/// constructs no Avalonia control, so these tests pin what the section shows (the view model and
/// the notices file); the XAML compiler checks the bindings (x:DataType under CompileBindings).
/// </summary>
public class MobileAboutTests
{
    private static string Read(string repoRelativePath) =>
        File.ReadAllText(Path.Combine(BindingFacts.RepoRoot(), repoRelativePath.Replace('/', Path.DirectorySeparatorChar)));

    [Fact]
    public void The_version_is_the_app_version_from_Directory_Build_props()
    {
        var declared = Regex.Match(Read("Directory.Build.props"), "<DaqifiAppVersion>([^<]+)</DaqifiAppVersion>").Groups[1].Value;

        var version = new MobileAboutViewModel().Version;

        Assert.False(string.IsNullOrEmpty(declared));
        Assert.True(version == declared || version.StartsWith(declared + " (", StringComparison.Ordinal),
            $"ABOUT shows \"{version}\", but the app version is {declared}.");
    }

    [Theory]
    [InlineData("store/listing-copy.md")]
    [InlineData("store/apple-listing-copy.md")]
    [InlineData("store/microsoft-store-listing.md")]
    public void The_privacy_policy_is_the_one_the_store_listings_give(string listing) =>
        Assert.Contains(MobileAboutViewModel.PrivacyPolicyUri.ToString(), Read(listing));

    [Theory]
    [InlineData("Daqifi.Avalonia/Daqifi.Desktop/ViewModels/DaqifiViewModel.cs", "OpenHelp() =>")]
    [InlineData("Daqifi.Avalonia/Views/MobileMainView.axaml.cs", "OnHelp(object? sender, RoutedEventArgs e) =>")]
    public void Help_opens_the_user_guide(string file, string handler) =>
        Assert.Contains($"{handler} _ = WebLink.OpenAsync(MobileAboutViewModel.GuideUri.AbsoluteUri", Read(file));

    /// <summary>The guide is the only way from HELP to the support page.</summary>
    [Fact]
    public void The_user_guide_exists_and_leads_to_the_support_page()
    {
        const string repository = "https://github.com/daqifi/daqifi-app/blob/main/";
        var address = MobileAboutViewModel.GuideUri.ToString();

        Assert.StartsWith(repository, address);
        Assert.Contains($"]({MobileAboutViewModel.SupportUri})", Read(address[repository.Length..]));
    }

    [Fact]
    public void The_licenses_page_reads_the_embedded_notices()
    {
        var licenses = new MobileAboutViewModel().Licenses;

        Assert.Equal("Third-party notices", licenses[0].Title);
        Assert.Contains(licenses, notice => notice.Title == "Avalonia" && notice.Body.Contains("License: MIT"));
        Assert.All(licenses, notice => Assert.False(string.IsNullOrWhiteSpace(notice.Body), $"\"{notice.Title}\" has no text."));
    }

    /// <summary>
    /// MIT, BSD-3-Clause, Apache-2.0 and OFL-1.1 ask that the license text goes with the copy, so
    /// each license a component names must have its full text on the page.
    /// </summary>
    [Fact]
    public void Every_license_that_a_component_names_has_its_full_text()
    {
        var licenses = new MobileAboutViewModel().Licenses;
        var fullTexts = licenses.Where(n => n.Title.EndsWith("(full text)", StringComparison.Ordinal)).Select(n => n.Title).ToList();
        var named = licenses
            .SelectMany(n => n.Body.Split('\n'))
            .Where(line => line.StartsWith("License: ", StringComparison.Ordinal))
            .Select(line => line["License: ".Length..])
            .Distinct()
            .ToList();

        var textFor = new Dictionary<string, string>
        {
            ["MIT"] = "MIT License (full text)",
            ["BSD-3-Clause"] = "BSD-3-Clause (full text)",
            ["Apache-2.0"] = "Apache License 2.0 (full text)",
            ["SIL Open Font License 1.1"] = "SIL Open Font License 1.1 (full text)",
            ["Bitstream Vera Fonts License"] = "Bitstream Vera Fonts License (full text)",
        };
        foreach (var license in named)
        {
            // The public domain has no license text.
            if (license is "Public domain") { continue; }

            var keys = textFor.Keys.Where(key => Regex.IsMatch(license, $@"(^|\W){Regex.Escape(key)}(\W|$)")).ToList();
            Assert.True(keys.Count > 0, $"The license \"{license}\" has no full text on the page. Add it to ThirdPartyNotices.txt.");
            Assert.All(keys, key => Assert.Contains(textFor[key], fullTexts));
        }
    }

    /// <summary>
    /// The list stays correct after a dependency update: every package that the phone heads ship is
    /// named by a component's "Packages:" line, and no line names a package that is gone.
    /// </summary>
    [Fact]
    public void The_notices_name_every_package_the_phone_heads_ship_and_no_other()
    {
        var patterns = Read("Daqifi.Avalonia/ThirdPartyNotices.txt")
            .ReplaceLineEndings("\n").Split('\n')
            .Where(line => line.StartsWith("Packages: ", StringComparison.Ordinal))
            .SelectMany(line => line["Packages: ".Length..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToList();
        var packages = new[] { "Daqifi.Avalonia.iOS/packages.lock.json", "Daqifi.Avalonia.Android/packages.lock.json" }
            .SelectMany(LockedPackages)
            .ToHashSet(StringComparer.Ordinal);

        var missing = packages.Where(package => !patterns.Any(pattern => Matches(pattern, package))).Order().ToList();
        var stale = patterns.Where(pattern => !packages.Any(package => Matches(pattern, package))).ToList();

        Assert.True(missing.Count == 0,
            "ThirdPartyNotices.txt names no component for: " + string.Join(", ", missing) +
            ". Add the component, its license and copyright, and the package to its \"Packages:\" line.");
        Assert.True(stale.Count == 0, "ThirdPartyNotices.txt names packages that no phone head ships: " + string.Join(", ", stale));
    }

    [Fact]
    public void The_notices_name_every_vendored_component()
    {
        var notices = Read("Daqifi.Avalonia/ThirdPartyNotices.txt");
        foreach (var vendored in Directory.GetDirectories(Path.Combine(BindingFacts.RepoRoot(), "third_party")))
        {
            Assert.Contains(Path.GetFileName(vendored), notices, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// The drawer's scroll bar is at the ScrollViewer's right edge. In phone landscape it was drawn
    /// over the end of the text and the link icons (#1013 review), so the side margins must be the
    /// ScrollViewer's Padding (inside it), and the Grid around it must have no side margin.
    /// </summary>
    [Fact]
    public void The_settings_side_margins_are_inside_the_scroll_viewer()
    {
        var root = System.Xml.Linq.XDocument.Parse(Read("Daqifi.Avalonia/Views/MobileMainView.axaml")).Root!;
        var scroller = root.Descendants()
            .Single(element => element.Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == "SettingsScroller"));

        Assert.Equal("24,0", scroller.Attribute("Padding")?.Value);
        Assert.Equal("0,28,0,0", scroller.Parent?.Attribute("Margin")?.Value);
    }

    [Fact]
    public void Notices_split_at_each_rule_into_a_title_and_a_body()
    {
        var notices = MobileAboutViewModel.ParseNotices("Intro\n\nWords.\n\n====\n\nOne\nLicense: MIT\r\n=====\nTwo\n");

        Assert.Equal(
            [new LicenseNotice("Intro", "Words."), new LicenseNotice("One", "License: MIT"), new LicenseNotice("Two", string.Empty)],
            notices);
    }

    private static bool Matches(string pattern, string package) =>
        pattern.EndsWith('*')
            ? package.StartsWith(pattern[..^1], StringComparison.Ordinal)
            : package == pattern;

    private static IEnumerable<string> LockedPackages(string lockFile)
    {
        using var document = JsonDocument.Parse(Read(lockFile));
        return document.RootElement.GetProperty("dependencies").EnumerateObject()
            .SelectMany(framework => framework.Value.EnumerateObject())
            .Where(package => package.Value.GetProperty("type").GetString() != "Project")
            .Select(package => package.Name)
            .ToList();
    }
}
