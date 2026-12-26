using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>The spectrum on the phone, in the place of the live trace.</summary>
public partial class SpectrumPhoneView : UserControl
{
    public SpectrumPhoneView()
    {
        InitializeComponent();
        LabPoll.Attach(this);
    }
}
