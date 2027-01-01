using Avalonia.Controls;
using Avalonia.Interactivity;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Desktop.View;

/// <summary>
/// Interaction logic for ExportDialog.xaml
/// </summary>
public partial class ExportDialog : Window
{
    public ExportDialog()
    {
        InitializeComponent();

        // The view model owns a CancellationTokenSource for the in-flight export. Nothing else in the
        // dialog lifecycle disposes it, so release it when the window closes.
        Closed += (_, _) => (DataContext as IDisposable)?.Dispose();

        Opened += (_, _) =>
        {
            if (DataContext is not ExportDialogViewModel { OpenWhenDone: true } export) { return; }

            export.WorkbookOpened += Close;
            export.ExportLoggingSessionsCommand.Execute(null);
        };
    }

    private void btnCancel_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void btnDone_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
