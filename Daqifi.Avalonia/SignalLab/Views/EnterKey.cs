using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;

namespace Daqifi.SignalLab.Views;

/// <summary>
/// Enter in a text box applies its text, as leaving the box does. For a box whose binding waits for the
/// focus to go (<c>UpdateSourceTrigger=LostFocus</c>): a half-written number must not start a search.
/// </summary>
public static class EnterKey
{
    public static readonly AttachedProperty<bool> AppliesProperty =
        AvaloniaProperty.RegisterAttached<TextBox, bool>("Applies", typeof(EnterKey));

    static EnterKey() => AppliesProperty.Changed.AddClassHandler<TextBox>((box, change) =>
    {
        box.KeyDown -= OnKeyDown;
        if (change.GetNewValue<bool>()) { box.KeyDown += OnKeyDown; }
    });

    public static bool GetApplies(TextBox box) => box.GetValue(AppliesProperty);

    public static void SetApplies(TextBox box, bool value) => box.SetValue(AppliesProperty, value);

    private static void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) { return; }
        e.Handled = true;
        BindingOperations.GetBindingExpressionBase(box, TextBox.TextProperty)?.UpdateSource();
        // On a phone the keyboard hides the result. It closes when no box has the focus.
        if (OperatingSystem.IsIOS() || OperatingSystem.IsAndroid())
        {
            TopLevel.GetTopLevel(box)?.FocusManager?.Focus(null);
        }
    }
}
