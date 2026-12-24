using Avalonia.Controls;
using Avalonia.Input;

namespace Daqifi.Desktop.View;

/// <summary>
/// A <see cref="ComboBox"/> for a page or a side panel that scrolls. A closed one from Avalonia that
/// has the focus takes the next or the previous item on each notch of the wheel, so a scroll over a box
/// that the user just set changed that setting. This one leaves the wheel to the page while its list is
/// closed.
/// </summary>
// Downstream-only: no upstream counterpart.
public sealed class DrawerComboBox : ComboBox
{
    /// <summary>The themes and styles of a plain ComboBox apply.</summary>
    protected override Type StyleKeyOverride => typeof(ComboBox);

    /// <inheritdoc />
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (IsDropDownOpen) { base.OnPointerWheelChanged(e); }
    }
}
