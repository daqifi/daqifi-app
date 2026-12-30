using Avalonia;
using Avalonia.Controls;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>Tells the pages of the phone shell that the on-screen keyboard covers a part of them.</summary>
/// <remarks>
/// The shell shrinks its content area to the part above the keyboard. On a phone on its side about 130 px are left,
/// so a page can hide what the user doesn't need while they type.
/// </remarks>
public sealed class KeyboardState : AvaloniaObject
{
    /// <summary>True for the content area of the shell, and all in it, while the keyboard covers a part of its place.</summary>
    public static readonly AttachedProperty<bool> IsOpenProperty =
        AvaloniaProperty.RegisterAttached<KeyboardState, Control, bool>("IsOpen", inherits: true);

    public static bool GetIsOpen(Control control) => control.GetValue(IsOpenProperty);

    public static void SetIsOpen(Control control, bool value) => control.SetValue(IsOpenProperty, value);
}
