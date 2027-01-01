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

    /// <param name="okLabel">The OK button's text; null keeps "OK".</param>
    /// <param name="actionLabel">When set, a button with this label beside OK, which returns
    /// <see cref="MessageBoxResult.Yes"/> (#1214). Only for <see cref="MessageBoxButton.OK"/>.</param>
    public MessageDialog(
        string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon,
        string? okLabel = null, string? actionLabel = null, string? yesLabel = null, string? noLabel = null)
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

        var ok = this.FindControl<Button>("OkButton")!;
        ok.IsVisible = button is MessageBoxButton.OK or MessageBoxButton.OKCancel;
        // With no other answer, Escape closes the box too (#1306).
        ok.IsCancel = button is MessageBoxButton.OK;
        if (okLabel is not null)
        {
            ok.Content = okLabel;
        }
        var cancel = this.FindControl<Button>("CancelButton")!;
        cancel.IsVisible =
            button is MessageBoxButton.OKCancel or MessageBoxButton.YesNoCancel;
        var yes = this.FindControl<Button>("YesButton")!;
        var hasNamedChoices = yesLabel is not null && noLabel is not null;
        if (hasNamedChoices)
        {
            yes.Content = yesLabel;
            this.FindControl<Button>("NoButton")!.Content = noLabel;
            // Three buttons with their own texts are wider than the box.
            Width = 520;
            this.FindControl<TextBlock>("MessageText")!.MaxWidth = 430;
        }
        if (button is MessageBoxButton.OKCancel || (button is MessageBoxButton.YesNoCancel && hasNamedChoices))
        {
            // A question before an action, for example "Stop and Quit". Return gives the safe answer, as
            // in the questions of the panes, also when a key is still down as the dialog opens.
            ok.IsDefault = false;
            yes.IsDefault = false;
            cancel.IsDefault = true;
            Opened += (_, _) => cancel.Focus();
        }
        yes.IsVisible =
            button is MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel;
        this.FindControl<Button>("NoButton")!.IsVisible =
            button is MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel;

        if (actionLabel is not null && button is MessageBoxButton.OK)
        {
            // The action is the next step, so it is the primary button and Enter takes it. OK only
            // closes the dialog, and so does Escape, so OK looks like Cancel.
            yes.Content = actionLabel;
            yes.IsVisible = true;
            ok.Theme = cancel.Theme;
            ok.IsDefault = false;
        }
    }

    private void OnOk(object? sender, RoutedEventArgs e) => Close(MessageBoxResult.OK);

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(MessageBoxResult.Cancel);

    private void OnYes(object? sender, RoutedEventArgs e) => Close(MessageBoxResult.Yes);

    private void OnNo(object? sender, RoutedEventArgs e) => Close(MessageBoxResult.No);
}
