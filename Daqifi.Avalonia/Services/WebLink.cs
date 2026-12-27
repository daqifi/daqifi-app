using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.UpdateVersion;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// Opens the web links of both heads. When a link does not open, the user gets the address to copy
/// (<see cref="WebLinkAnswer"/>): before, only the app log said it (#1417).
/// </summary>
public static class WebLink
{
    /// <summary>
    /// Opens <paramref name="address"/> in the browser, or shows it. It does not throw, so a click
    /// handler can start it and go on. An address that is not http or https is refused: the link of a
    /// notification or of release notes is data, and another scheme can start a program (#347).
    /// </summary>
    /// <param name="address">The address to open.</param>
    /// <param name="clicked">The control the user clicked; null for a command that has none (F1).</param>
    public static async Task OpenAsync(string address, Control? clicked = null)
    {
        if (!NotesMarkdown.IsWebLink(address))
        {
            AppLogger.Instance.Warning($"Refused a link that is not a web address: {address}");
            return;
        }

        try
        {
            if (!await TryAsync(address, uri => OpenInBrowserAsync(uri, Host(clicked))))
            {
                // Asked again: the panel of the link can be closed by now.
                WebLinkAnswer.Show(address, Host(clicked));
            }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, $"Could not show the address {address}");
        }
    }

    /// <summary>Whether <paramref name="open"/> opened the address. A failure is logged, not thrown.</summary>
    internal static async Task<bool> TryAsync(string address, Func<string, Task<bool>> open)
    {
        try
        {
            if (await open(address)) { return true; }

            AppLogger.Instance.Warning($"The system could not open {address}");
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"The system could not open {address}");
        }

        return false;
    }

    // The desktop does not use Avalonia's launcher: it starts the browser in the install folder, which
    // then stops each update (#1165). The launcher returns false, with no error, when no app takes the
    // address, for example on a phone with no browser.
    private static async Task<bool> OpenInBrowserAsync(string address, Control? host) =>
        OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()
            ? TopLevel.GetTopLevel(host)?.Launcher is { } launcher && await launcher.LaunchUriAsync(new Uri(address))
            : await ExternalLaunch.OpenUriAsync(address);

    private static Control? Host(Control? clicked) =>
        TopLevel.GetTopLevel(clicked) is null ? MainControl(Application.Current?.ApplicationLifetime) : clicked;

    /// <summary>
    /// The control whose TopLevel shows the app: the main window on the desktop, the main view on a
    /// phone. The phone runs under <see cref="ISingleViewApplicationLifetime"/>, which has no main
    /// window, so Copy diagnostics copied nothing there before (#853). The lifetime interfaces cannot
    /// be implemented outside Avalonia and the test project runs no Avalonia platform, so no unit test
    /// reaches this.
    /// </summary>
    internal static Control? MainControl(IApplicationLifetime? lifetime) => lifetime switch
    {
        IClassicDesktopStyleApplicationLifetime { MainWindow: { } main } => main,
        ISingleViewApplicationLifetime { MainView: { } view } => view,
        _ => null,
    };
}
