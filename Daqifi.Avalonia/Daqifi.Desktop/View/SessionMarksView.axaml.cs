using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform; // Avalonia 12: IClipboard.SetTextAsync is an extension method
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Logger;

namespace Daqifi.Desktop.View;

public partial class SessionMarksView : UserControl
{
    public SessionMarksView() => InitializeComponent();

    // The command runs after this event. The box of the new marker then has the focus: the user types its name.
    private void OnAdd(object? sender, RoutedEventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (DataContext is not SessionMarksViewModel { Newest: { } newest }) { return; }
        MarksList.UpdateLayout();
        var box = MarksList.ContainerFromItem(newest)?.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
        box?.Focus();
        box?.SelectAll();
        box?.BringIntoView();
    });

    /// <summary>Enter applies a name, as leaving its box does.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Enter || e.Source is not TextBox box) { return; }
        BindingOperations.GetBindingExpressionBase(box, TextBox.TextProperty)?.UpdateSource();
        e.Handled = true;
    }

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
