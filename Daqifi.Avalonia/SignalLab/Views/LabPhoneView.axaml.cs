using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>The signal lab on the phone, in the place of the live trace.</summary>
public partial class LabPhoneView : UserControl
{
    public LabPhoneView()
    {
        InitializeComponent();
        LabPoll.Attach(this);
    }
}
