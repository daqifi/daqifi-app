using Avalonia.Controls;
using Avalonia.Input.Platform; // Avalonia 12: IClipboard.SetTextAsync is an extension method
using Avalonia.Interactivity;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Logger;

namespace Daqifi.Desktop.View;

public partial class SessionMarksView : UserControl
{
    public SessionMarksView() => InitializeComponent();

    private async void OnCopy(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard || DataContext is not SessionMarksViewModel marks) { return; }
            await clipboard.SetTextAsync(marks.Text);
            CopyButton.Content = "COPIED";
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Could not copy the markers");
        }
    }
}
