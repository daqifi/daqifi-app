using Daqifi.Desktop.Common;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>
/// The ABOUT section of the phone's Settings drawer and its Open-source licenses page (#1004).
/// The phone had no place that showed the privacy policy, the licenses or, while connected, the
/// app version.
/// </summary>
public sealed class MobileAboutViewModel
{
    /// <summary>
    /// The privacy policy. The same URL that the Play, App Store and Microsoft Store listings give
    /// (<c>store/listing-copy.md</c>, <c>store/apple-listing-copy.md</c>).
    /// </summary>
    public static readonly Uri PrivacyPolicyUri = new("https://daqifi.com/privacy-policy/");

    /// <summary>The support page. The same page that HELP opens, on the phone and on the desktop.</summary>
    public static readonly Uri SupportUri = new("https://www.daqifi.com/support");

    /// <summary>The name of the embedded notices file (Daqifi.Avalonia.csproj).</summary>
    internal const string NoticesResource = "ThirdPartyNotices.txt";

    private readonly Lazy<IReadOnlyList<LicenseNotice>> _licenses = new(LoadLicenses);

    /// <summary>
    /// The version with its short commit, for example <c>4.0.2 (9f1c2ab)</c>: the text of the
    /// desktop drawer's VERSION row, from the same <see cref="AppVersion"/> values as the Sentry
    /// release, so the phone, the desktop and a crash report name one build.
    /// </summary>
    public string Version { get; } = AppUpdateViewModel.FormatVersion(AppVersion.Semantic, AppVersion.ShortBuildMetadata);

    /// <summary>
    /// The sections of <c>ThirdPartyNotices.txt</c>: the introduction, one per component, then the
    /// full license texts. Read on first use, so the start-up path does not read the file.
    /// </summary>
    public IReadOnlyList<LicenseNotice> Licenses => _licenses.Value;

    private static IReadOnlyList<LicenseNotice> LoadLicenses()
    {
        using var stream = typeof(MobileAboutViewModel).Assembly.GetManifestResourceStream(NoticesResource)
            ?? throw new InvalidOperationException($"The embedded resource {NoticesResource} is missing.");
        using var reader = new StreamReader(stream);
        return ParseNotices(reader.ReadToEnd());
    }

    /// <summary>
    /// Splits the notices text into sections at each line of '=' characters. The first line of a
    /// section is its title and the remaining lines are its body.
    /// </summary>
    internal static IReadOnlyList<LicenseNotice> ParseNotices(string text)
    {
        var sections = new List<LicenseNotice>();
        var lines = new List<string>();

        void Flush()
        {
            var section = string.Join('\n', lines).Trim();
            lines.Clear();
            if (section.Length == 0) { return; }

            var newline = section.IndexOf('\n');
            sections.Add(newline < 0
                ? new LicenseNotice(section, string.Empty)
                : new LicenseNotice(section[..newline].Trim(), section[(newline + 1)..].Trim()));
        }

        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.Length > 0 && line.All(c => c == '=')) { Flush(); }
            else { lines.Add(line); }
        }
        Flush();
        return sections;
    }
}

/// <summary>One section of the Open-source licenses page.</summary>
public sealed record LicenseNotice(string Title, string Body);
