using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Avalonia.Views;

/// <summary>The address of a web link that did not open, with a button that copies it (#1417).</summary>
public partial class WebLinkAnswer : UserControl
{
    private static Flyout? _open;
    private readonly IClipboard? _clipboard;

    public WebLinkAnswer() => InitializeComponent();

    private WebLinkAnswer(string address, IClipboard? clipboard) : this()
    {
        AddressText.Text = address;
        _clipboard = clipboard;
    }

    /// <summary>
    /// Shows <paramref name="address"/> in the middle of the window or phone screen that holds
    /// <paramref name="host"/>. Always there, because a link can be at the edge of a small screen, and
    /// F1 and the macOS menu have no control to show it at.
    /// </summary>
    public static void Show(string address, Control? host)
    {
        if (TopLevel.GetTopLevel(host) is not { Content: Control content } top) { return; }

        CloseOpen();
        // 48 is the space of the flyout around the card and beside it. A wider card is cut at the edge.
        var answer = new WebLinkAnswer(address, top.Clipboard) { MaxWidth = Math.Clamp(content.Bounds.Width - 48, 120, 360) };
        var flyout = new Flyout
        {
            Content = answer,
            Placement = PlacementMode.Center,
            FlyoutPresenterTheme = (ControlTheme?)answer.Resources["Card"],
        };
        flyout.Closed += (_, _) => { if (ReferenceEquals(_open, flyout)) { _open = null; } };
        _open = flyout;
        flyout.ShowAt(content);
    }

    /// <summary>Closes the answer, for the Back gesture of Android. False when none is open.</summary>
    public static bool CloseOpen()
    {
        if (_open is not { } flyout) { return false; }

        _open = null;
        flyout.Hide();
        return true;
    }

    private async void OnCopy(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_clipboard is not null)
            {
                await _clipboard.SetTextAsync(AddressText.Text);
                CopyButton.Content = "Copied";
                return;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Could not copy the address of a link");
        }

        Hint.Text = "Couldn't copy the address. Type it in a browser:";
    }
}
