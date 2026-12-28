using Daqifi.Avalonia.Services;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Daqifi.Desktop.UpdateVersion;

namespace Daqifi.Desktop.View.Flyouts;

/// <summary>
/// Interaction logic for NotificationsFlyout.xaml
/// </summary>
public partial class NotificationsFlyout : UserControl
{
    public NotificationsFlyout()
    {
        InitializeComponent();
    }

    // WPF Hyperlink/RequestNavigate → Button carrying the target URI in Tag;
    // opening the browser stays a view-only concern like upstream.
    // Static, so that the links of the release notes in the settings drawer (#347) use this same
    // handler: ReleaseNotesText wires each link button's Click to it.
    internal static void Hyperlink_RequestNavigate(object? sender, RoutedEventArgs e)
    {
        var link = sender as Control;
        Navigate(link?.Tag, address => _ = WebLink.OpenAsync(address, link));
        e.Handled = true;
    }

    /// <summary>
    /// Opens <paramref name="target"/>, the Tag of the clicked link, in the system browser when it is
    /// an http or https address, and returns whether it did. Anything else opens nothing: the release
    /// notes are remote content, and shell-opening a <c>file:</c> address or another scheme can start
    /// a program (#347).
    /// </summary>
    /// <param name="target">The clicked control's Tag.</param>
    /// <param name="open">Opens the address: <see cref="WebLink"/>, or what a test supplies.</param>
    internal static bool Navigate(object? target, Action<string> open)
    {
        if (target?.ToString() is not { } uri || !NotesMarkdown.IsWebLink(uri)) { return false; }

        open(uri);
        return true;
    }
}
