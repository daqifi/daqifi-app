using Avalonia.Controls;
using Avalonia.Input;

namespace Daqifi.Desktop.View;

/// <summary>Gives focus back to the control that opened a drawer or a confirmation.</summary>
// Downstream-only: no upstream counterpart.
internal static class FocusReturn
{
    /// <summary>
    /// The method to focus <paramref name="opener"/> with when the panel closes. Read it when the
    /// panel opens. Avalonia draws the focus ring for Tab, so Tab is right only for an opener that
    /// had the ring: a keyboard user keeps it, and a mouse click does not get one (#1267).
    /// </summary>
    internal static NavigationMethod MethodFor(Control? opener) =>
        opener?.Classes.Contains(":focus-visible") == true ? NavigationMethod.Tab : NavigationMethod.Unspecified;
}
