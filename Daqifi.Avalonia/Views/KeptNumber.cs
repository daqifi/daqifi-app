using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// A box for a number that the app holds to a range. When the user leaves the box, or presses Enter,
/// it shows the number that the app kept: <c>views:KeptNumber.ShowOnLeave="True"</c>.
/// </summary>
/// <remarks>
/// An announcement of the property is not sufficient. A two-way binding ignores an announcement of
/// the value that it already had, so with the rate at its limit a higher number stayed in the box,
/// although the board ran at the limit.
/// </remarks>
// Downstream-only: no upstream counterpart.
public static class KeptNumber
{
    public static readonly AttachedProperty<bool> ShowOnLeaveProperty =
        AvaloniaProperty.RegisterAttached<TextBox, bool>("ShowOnLeave", typeof(KeptNumber));

    static KeptNumber() =>
        ShowOnLeaveProperty.Changed.AddClassHandler<TextBox>((box, e) =>
        {
            box.LostFocus -= OnLostFocus;
            box.KeyDown -= OnKeyDown;
            if (e.NewValue is true)
            {
                box.LostFocus += OnLostFocus;
                box.KeyDown += OnKeyDown;
            }
        });

    public static bool GetShowOnLeave(TextBox box) => box.GetValue(ShowOnLeaveProperty);

    public static void SetShowOnLeave(TextBox box, bool value) => box.SetValue(ShowOnLeaveProperty, value);

    /// <summary>
    /// Writes the number in the box of <paramref name="view"/> that has the focus, for a way out that
    /// does not take the focus away first.
    /// </summary>
    internal static void Write(Visual view)
    {
        if (view.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(b => b.IsFocused && GetShowOnLeave(b)) is { } box)
        {
            WriteAndShow(box);
        }
    }

    private static void OnLostFocus(object? sender, RoutedEventArgs e) => Show((TextBox)sender!);

    private static void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Show((TextBox)sender!); }
    }

    private static void Show(TextBox box)
    {
        // A drawer that closes hides its box, and the device of the drawer can be gone then.
        if (box.IsEffectivelyVisible) { WriteAndShow(box); }
    }

    private static void WriteAndShow(TextBox box)
    {
        if (BindingOperations.GetBindingExpressionBase(box, TextBox.TextProperty) is not { } binding) { return; }

        // First the number that the binding did not write yet, or the next line drops it.
        binding.UpdateSource();
        // Also for a text that is not a number, for example "50,000" or an empty box: it goes back too,
        // and with it the words of the exception that the box shows for it.
        binding.UpdateTarget();
    }
}
