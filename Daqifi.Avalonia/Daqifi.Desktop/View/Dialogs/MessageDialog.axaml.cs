using Avalonia.Controls;
using Avalonia.Interactivity;
using Daqifi.Desktop.Services;
using Optris.Icons.Avalonia;

namespace Daqifi.Desktop.View.Dialogs;

/// <summary>
/// Owned replacement for WPF's MessageBox (hal: message_box). Only
/// DialogService/IMessageBoxService construct it — the dialog_service
/// mechanism owns every dialog path.
/// </summary>
public partial class MessageDialog : Window
{
    public MessageDialog()
    {
        InitializeComponent();
    }

    /// <param name="actionLabel">When set, a button with this label beside OK, which returns
    /// <see cref="MessageBoxResult.Yes"/> (#1214). Only for <see cref="MessageBoxButton.OK"/>.</param>
    public MessageDialog(
        string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon, string? actionLabel = null)
        : this()
    {
        Title = caption;
        this.FindControl<TextBlock>("MessageText")!.Text = messageBoxText;

        var glyph = this.FindControl<Icon>("IconGlyph")!;
        glyph.IsVisible = icon != MessageBoxImage.None;
        glyph.Value = icon switch
        {
            MessageBoxImage.Error => "mdi-alert-circle",
            MessageBoxImage.Warning => "mdi-alert",
            MessageBoxImage.Question => "mdi-help-circle-outline",
            _ => "mdi-information-outline",
        };

        this.FindControl<Button>("OkButton")!.IsVisible =
            button is MessageBoxButton.OK or MessageBoxButton.OKCancel;
        this.FindControl<Button>("CancelButton")!.IsVisible =
            button is MessageBoxButton.OKCancel or MessageBoxButton.YesNoCancel;
        this.FindControl<Button>("YesButton")!.IsVisible =
            button is MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel;
        this.FindControl<Button>("NoButton")!.IsVisible =
            button is MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel;

        if (actionLabel is not null && button is MessageBoxButton.OK)
        {
            // The action is the next step, so it is the accent button and Enter takes it. OK only
            // closes the dialog, and so does Escape.
            var action = this.FindControl<Button>("YesButton")!;
            action.Content = actionLabel;
            action.IsVisible = true;
            action.Classes.Add("accent");
            var ok = this.FindControl<Button>("OkButton")!;
            ok.IsDefault = false;
            ok.IsCancel = true;
        }
    }

    private void OnOk(object? sender, RoutedEventArgs e) => Close(MessageBoxResult.OK);

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(MessageBoxResult.Cancel);

    private void OnYes(object? sender, RoutedEventArgs e) => Close(MessageBoxResult.Yes);

    private void OnNo(object? sender, RoutedEventArgs e) => Close(MessageBoxResult.No);
}
