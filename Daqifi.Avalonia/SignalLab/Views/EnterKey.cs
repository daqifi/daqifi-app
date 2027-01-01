using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Daqifi.SignalLab.Views;

/// <summary>
/// Enter in a text box for a number applies its text, as leaving the box does. For a box whose binding waits for the
/// focus to go (<c>UpdateSourceTrigger=LostFocus</c>): a half-written number must not start a search.
/// </summary>
public static class EnterKey
{
    public static readonly AttachedProperty<bool> AppliesProperty =
        AvaloniaProperty.RegisterAttached<TextBox, bool>("Applies", typeof(EnterKey));

    /// <summary>
    /// The text of the number that is used. A text that is no number changes nothing, so the box shows this one again.
    /// It has its own binding: the one of the text does not write to the box when its source did not change.
    /// </summary>
    public static readonly AttachedProperty<string?> UsedProperty =
        AvaloniaProperty.RegisterAttached<TextBox, string?>("Used", typeof(EnterKey));

    /// <summary>The user is writing in the box, and its text is not used yet. What was computed with the old number is out of date.</summary>
    public static readonly AttachedProperty<bool> IsEditedProperty =
        AvaloniaProperty.RegisterAttached<TextBox, bool>("IsEdited", typeof(EnterKey));

    /// <summary>The box is for a text and not for a number, so each text stays in it.</summary>
    public static readonly AttachedProperty<bool> IsTextProperty =
        AvaloniaProperty.RegisterAttached<TextBox, bool>("IsText", typeof(EnterKey));

    static EnterKey() => AppliesProperty.Changed.AddClassHandler<TextBox>((box, change) =>
    {
        box.KeyDown -= OnKeyDown;
        box.LostFocus -= OnLostFocus;
        box.PropertyChanged -= OnPropertyChanged;
        if (!change.GetNewValue<bool>()) { return; }
        box.KeyDown += OnKeyDown;
        box.LostFocus += OnLostFocus;
        box.PropertyChanged += OnPropertyChanged;
    });

    public static bool GetApplies(TextBox box) => box.GetValue(AppliesProperty);

    public static void SetApplies(TextBox box, bool value) => box.SetValue(AppliesProperty, value);

    public static string? GetUsed(TextBox box) => box.GetValue(UsedProperty);

    public static void SetUsed(TextBox box, string? value) => box.SetValue(UsedProperty, value);

    public static bool GetIsEdited(TextBox box) => box.GetValue(IsEditedProperty);

    public static void SetIsEdited(TextBox box, bool value) => box.SetValue(IsEditedProperty, value);

    public static bool GetIsText(TextBox box) => box.GetValue(IsTextProperty);

    public static void SetIsText(TextBox box, bool value) => box.SetValue(IsTextProperty, value);

    /// <summary>At each letter. The event for a changed text comes later, so an old result would stay for a moment.</summary>
    private static void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != TextBox.TextProperty || sender is not TextBox box) { return; }
        SetIsEdited(box, box.IsKeyboardFocusWithin && (box.Text ?? string.Empty) != (GetUsed(box) ?? string.Empty));
    }

    private static void OnLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox box) { Apply(box); }
    }

    private static void Apply(TextBox box)
    {
        BindingOperations.GetBindingExpressionBase(box, TextBox.TextProperty)?.UpdateSource();
        if (!GetIsText(box) && !string.IsNullOrWhiteSpace(box.Text) && !LabFormat.TryRead(box.Text, out _))
        {
            box.SetCurrentValue(TextBox.TextProperty, GetUsed(box));
        }

        SetIsEdited(box, false);
    }

    private static void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) { return; }
        e.Handled = true;
        Apply(box);
        // On a phone the keyboard hides the result. It closes when no box has the focus.
        if (OperatingSystem.IsIOS() || OperatingSystem.IsAndroid())
        {
            TopLevel.GetTopLevel(box)?.FocusManager?.Focus(null);
        }
    }
}
