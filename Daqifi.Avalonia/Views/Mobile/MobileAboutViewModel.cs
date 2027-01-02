using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>
/// The ABOUT section of the phone's Settings drawer and its Open-source licenses page (#1004).
/// The phone had no place that showed the privacy policy, the licenses or, while connected, the
/// app version. Share app logs sends the app's log to support (#1176).
/// </summary>
public sealed partial class MobileAboutViewModel : ObservableObject
{
    /// <summary>
    /// The privacy policy. The same URL that the Play, App Store and Microsoft Store listings give
    /// (<c>store/listing-copy.md</c>, <c>store/apple-listing-copy.md</c>).
    /// </summary>
    public static readonly Uri PrivacyPolicyUri = new("https://daqifi.com/privacy-policy/");

    /// <summary>
    /// The user guide: what HELP opens, on the phone and on the desktop. Its last section leads to
    /// <see cref="SupportUri"/>, but no page of the website leads to the guide. The file on <c>main</c>
    /// describes the published version.
    /// </summary>
    public static readonly Uri GuideUri = new("https://github.com/daqifi/daqifi-app/blob/main/docs/user-guide.md");

    /// <summary>The support page.</summary>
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

    /// <summary>
    /// The phone head's share sheet. The desktop registers none, and the item is then hidden.
    /// </summary>
    internal IFileSharer? Sharer { get; set; } = FileSharer.Current;

    /// <summary>The folder the app's logger writes to. Null is <see cref="AppDataPaths.LogDirectory"/>,
    /// read at the share and not when the view is built, so the start-up path does not read it.</summary>
    internal string? LogDirectory { get; set; }

    /// <summary>Whether Settings shows Share app logs: only a head with a share sheet.</summary>
    public bool CanShareLogs => Sharer is not null;

    /// <summary>True while the log is packed and the sheet opens; the item is disabled.</summary>
    [ObservableProperty]
    private bool _isSharingLogs;

    /// <summary>Why the last share did not open the sheet, below the item; empty when it did.</summary>
    [ObservableProperty]
    private string _shareLogsMessage = string.Empty;

    /// <summary>
    /// Packs the current and the previous app log into one zip in the share folder
    /// (<see cref="AppLogShare.WriteShareFile"/>) and opens the system share sheet with it, so the
    /// user can send the log to support by mail or chat (#1176). Failures are logged and shown
    /// below the item, never thrown.
    /// </summary>
    /// <param name="anchor">Where the user tapped, for the iPad popover; see <see cref="IFileSharer.ShareAsync"/>.</param>
    public async Task ShareLogsAsync(Rect? anchor)
    {
        if (IsSharingLogs || Sharer is not { } sharer) { return; }

        IsSharingLogs = true;
        ShareLogsMessage = string.Empty;
        try
        {
            var logDirectory = LogDirectory ?? AppDataPaths.LogDirectory;
            string? path;
            try
            {
                path = await Task.Run(() => AppLogShare.WriteShareFile(logDirectory, sharer.ShareDirectory, DateTime.Now));
            }
            catch (Exception ex)
            {
                AppLogger.Instance.Error(ex, "Mobile: could not write the app log to share");
                ShareLogsMessage = "Couldn't prepare the app log. Nothing was shared. Try again.";
                return;
            }

            if (path is null)
            {
                ShareLogsMessage = "There is no app log to share yet.";
                return;
            }

            try
            {
                await sharer.ShareAsync(path, AppLogShare.MimeType, anchor);
            }
            catch (Exception ex)
            {
                AppLogger.Instance.Error(ex, "Mobile: could not open the share sheet for the app log");
                ShareLogsMessage = "Couldn't open the share sheet. Try again.";
            }
        }
        finally
        {
            IsSharingLogs = false;
        }
    }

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
