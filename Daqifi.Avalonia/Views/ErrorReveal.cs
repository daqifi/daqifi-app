using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// Scrolls the error text of a text box into view when it shows or changes while the user types.
/// </summary>
/// <remarks>
/// Focus scrolls only the box into view. At the 720 x 480 minimum window, and on a phone with the
/// keyboard open, the reason under the SCALING box was then below the edge (#1276).
/// </remarks>
internal static class ErrorReveal
{
    public static void Attach(TextBox box, TextBlock error) =>
        error.PropertyChanged += (_, e) =>
        {
            if (e.Property != Visual.IsVisibleProperty && e.Property != TextBlock.TextProperty) { return; }
            if (!error.IsVisible || !box.IsFocused) { return; }

            // Below layout, so the text has its new place and height. The 8 is space below the text.
            Dispatcher.UIThread.Post(
                () => error.BringIntoView(new Rect(error.Bounds.Size).Inflate(new Thickness(0, 0, 0, 8))),
                DispatcherPriority.Background);
        };
}
