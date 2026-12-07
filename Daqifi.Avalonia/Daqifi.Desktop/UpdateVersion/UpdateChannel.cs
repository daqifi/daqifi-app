using Daqifi.Desktop.Common;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.UpdateVersion;

/// <summary>
/// Which releases the updater offers (#349): stable releases only, or betas too.
/// </summary>
/// <remarks>
/// <para>
/// A beta is a GitHub release marked as a prerelease, with a version such as <c>3.4.0-beta.1</c>.
/// Beta and stable releases share the Velopack channel of each platform (<c>win</c>,
/// <c>win-arm64</c>, <c>linux</c>), so this choice only decides whether a check reads the
/// prereleases. It never changes the platform channel.
/// </para>
/// <para>
/// The updater does not install an older version. A user who turns betas off while on a beta that
/// is newer than the latest stable release keeps that beta until a stable release is newer. Then
/// the stable release installs as an ordinary update, because <c>3.4.0</c> is newer than
/// <c>3.4.0-beta.2</c>.
/// </para>
/// </remarks>
public static class UpdateChannel
{
    /// <summary>
    /// True when <paramref name="version"/> is a prerelease, such as <c>3.4.0-beta.1</c>. Takes the
    /// version without build metadata, as <see cref="AppVersion.Semantic"/> gives it.
    /// </summary>
    public static bool IsPrerelease(string? version) => version?.Contains('-') == true;

    /// <summary>
    /// Whether a check offers betas: the user's choice in Settings, or, until the user chooses,
    /// whether this copy is itself a beta. The default is what #503 shipped: a beta follows betas,
    /// and once a stable release replaces it, it follows stable releases only.
    /// </summary>
    public static bool ReceivesBetas(bool? receiveBetaUpdates, string? installedVersion) =>
        receiveBetaUpdates ?? IsPrerelease(installedVersion);

    /// <summary>
    /// <see cref="ReceivesBetas(bool?, string?)"/> for this copy, from the saved setting. The update
    /// source asks before each check, so a change in Settings applies to the next check.
    /// </summary>
    public static bool ReceivesBetas() =>
        ReceivesBetas(DaqifiSettings.Instance.ReceiveBetaUpdates, AppVersion.Semantic);
}
