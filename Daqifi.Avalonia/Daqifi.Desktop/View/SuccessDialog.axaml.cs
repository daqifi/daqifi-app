using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Daqifi.Desktop.View;

/// <summary>
/// Interaction logic for SuccessDialog.xaml
/// </summary>
public partial class SuccessDialog : Window
{
    public SuccessDialog()
    {
        InitializeComponent();
    }

    private void btnOk_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
