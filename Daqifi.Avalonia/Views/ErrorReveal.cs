using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// Scrolls the answer to a tap into view: an error text, or another control that shows a result.
/// </summary>
/// <remarks>
/// Focus scrolls only the box into view. At the 720 x 480 minimum window, and on a phone with the
/// keyboard open, the reason under the SCALING box was then below the edge (#1276). On a phone page
/// that scrolls, the answer to a button can also be off the screen, and then nothing seems to change.
/// </remarks>
internal static class ErrorReveal
{
    /// <summary>Scrolls <paramref name="error"/> into view when it shows or changes while the user
    /// types in <paramref name="box"/>.</summary>
    public static void Attach(TextBox box, TextBlock error) => Attach(error, () => box.IsFocused);

    /// <summary>Scrolls <paramref name="answer"/> into view when it shows, and when its text changes.</summary>
    public static void Attach(Control answer) => Attach(answer, static () => true);

    /// <summary>The same, but only while <paramref name="applies"/> gives true.</summary>
    public static void Attach(Control answer, Func<bool> applies) =>
        answer.PropertyChanged += (_, e) =>
        {
            if (e.Property != Visual.IsVisibleProperty && e.Property != TextBlock.TextProperty) { return; }
            if (!answer.IsVisible || answer is TextBlock { Text: null or "" } || !applies()) { return; }

            // Below layout, so the answer has its new place and height. The 8 is space below it.
            Dispatcher.UIThread.Post(
                () => answer.BringIntoView(new Rect(answer.Bounds.Size).Inflate(new Thickness(0, 0, 0, 8))),
                DispatcherPriority.Background);
        };
}
