using Avalonia.Controls;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>The phone's Device sheet (#628). See <see cref="MobileDeviceSheetViewModel"/>.</summary>
public partial class DeviceMobileView : UserControl
{
    public DeviceMobileView()
    {
        InitializeComponent();
        // Each answer is below its button. With the button at the bottom of the screen, it was below it.
        foreach (var answer in (Control[])[LoggingModeAnswer, NetworkApplying, NetworkNote, NetworkApplied, NetworkAnswer, RebootQuestion, RebootAnswer])
        {
            ErrorReveal.Attach(answer);
        }
    }
}
