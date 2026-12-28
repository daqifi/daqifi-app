using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Daqifi.Desktop.View;

/// <summary>
/// Interaction logic for DuplicateDeviceDialog.xaml
/// </summary>
public partial class DuplicateDeviceDialog : Window
{
    public enum DuplicateDeviceDialogResult
    {
        KeepExisting,
        SwitchToNew,
        Cancel
    }

    public DuplicateDeviceDialogResult Result { get; private set; } = DuplicateDeviceDialogResult.Cancel;

    public DuplicateDeviceDialog()
    {
        InitializeComponent();
    }

    // WPF `DialogResult = x; Close();` → Avalonia `Close(x)` (the ShowDialog<bool?> result).
    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (SwitchToNewRadio.IsChecked == true)
        {
            Result = DuplicateDeviceDialogResult.SwitchToNew;
        }
        else
        {
            Result = DuplicateDeviceDialogResult.KeepExisting;
        }

        Close(true);
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        Result = DuplicateDeviceDialogResult.Cancel;
        Close(false);
    }
}
