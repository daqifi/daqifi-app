using Avalonia.Controls;

namespace Daqifi.Desktop.View.Prototype;

/// <summary>
/// Interaction logic for LiveGraphPane.xaml
/// </summary>
// WPF declares the UserControl base in the .xaml x:Class partial; Avalonia needs it in code-behind.
public partial class LiveGraphPane : UserControl
{
    /// <summary>
    /// Initializes a new instance of the <see cref="LiveGraphPane"/> user control.
    /// </summary>
    public LiveGraphPane()
    {
        InitializeComponent();
    }
}
