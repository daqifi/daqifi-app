using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Daqifi.Desktop.View.Dialogs;

namespace Daqifi.Desktop.Services;

// Dialect note (hal: message_box): the sync WPF Show becomes ShowAsync —
// Avalonia dialogs never block the UI thread.
public interface IMessageBoxService
{
    Task<MessageBoxResult> ShowAsync(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon);

    /// <summary>
    /// Shows the message with an OK button and one more button, <paramref name="actionLabel"/>, for the
    /// next step (#1214). Returns <see cref="MessageBoxResult.Yes"/> when the user picks the action.
    /// Downstream addition. A service with no such button shows the message with OK only.
    /// </summary>
    Task<MessageBoxResult> ShowWithActionAsync(string messageBoxText, string caption, string actionLabel, MessageBoxImage icon)
        => ShowAsync(messageBoxText, caption, MessageBoxButton.OK, icon);

    /// <summary>
    /// Shows a question with two actions, <paramref name="yesLabel"/> and <paramref name="noLabel"/>, and Cancel.
    /// Return and Escape cancel. Downstream addition.
    /// </summary>
    Task<MessageBoxResult> ShowChoiceAsync(string messageBoxText, string caption, string yesLabel, string noLabel, MessageBoxImage icon)
        => ShowAsync(messageBoxText, caption, MessageBoxButton.YesNoCancel, icon);
}

// Upstream WpfMessageBoxService → AvaloniaMessageBoxService (recorded rename).
// Ownerless System.Windows.MessageBox.Show → MessageDialog owned by the app
// main window, per the dialog_service mechanism invariant.
public class AvaloniaMessageBoxService : IMessageBoxService
{
    public Task<MessageBoxResult> ShowAsync(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
        => ShowAsync(messageBoxText, caption, button, icon, okLabel: null);

    /// <summary>The same box, with its own text on the OK button.</summary>
    /// <param name="okLabel">
    /// The OK button's text, for a question whose answer is an action, for example "Stop and Quit"
    /// (#1218). Null keeps "OK".
    /// </param>
    // Downstream-only: the WPF MessageBox had fixed button texts.
    public async Task<MessageBoxResult> ShowAsync(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon, string? okLabel)
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } main })
        {
            var dialog = new MessageDialog(messageBoxText, caption, button, icon, okLabel);
            return await dialog.ShowDialog<MessageBoxResult>(main);
        }

        // No desktop lifetime (headless run) — nothing can own a dialog.
        return MessageBoxResult.None;
    }

    public async Task<MessageBoxResult> ShowChoiceAsync(string messageBoxText, string caption, string yesLabel, string noLabel, MessageBoxImage icon)
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } main })
        {
            var dialog = new MessageDialog(messageBoxText, caption, MessageBoxButton.YesNoCancel, icon, yesLabel: yesLabel, noLabel: noLabel);
            return await dialog.ShowDialog<MessageBoxResult>(main);
        }

        // No desktop lifetime (headless run) — nothing can own a dialog.
        return MessageBoxResult.None;
    }

    public async Task<MessageBoxResult> ShowWithActionAsync(string messageBoxText, string caption, string actionLabel, MessageBoxImage icon)
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } main })
        {
            var dialog = new MessageDialog(messageBoxText, caption, MessageBoxButton.OK, icon, actionLabel: actionLabel);
            return await dialog.ShowDialog<MessageBoxResult>(main);
        }

        // No desktop lifetime: the phone shows the outcome inline, with its own action (#521).
        return MessageBoxResult.None;
    }
}
