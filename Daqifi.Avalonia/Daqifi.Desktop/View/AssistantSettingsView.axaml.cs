using Avalonia.Controls;
using Avalonia.Input.Platform; // Avalonia 12: IClipboard.SetTextAsync is an extension method
using Avalonia.Interactivity;
using Daqifi.Desktop.Assistant;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.View;

/// <summary>The access for an AI assistant in the settings drawer.</summary>
public partial class AssistantSettingsView : UserControl
{
    public AssistantSettingsView() => InitializeComponent();

    private void OnCopyClaudeCode(object? sender, RoutedEventArgs e) => Copy(CopyClaudeCode, AssistantViewModel.ClaudeCodeSetup);

    private void OnCopyJson(object? sender, RoutedEventArgs e) => Copy(CopyJson, AssistantViewModel.JsonSetup);

    private async void Copy(Button button, string text)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) { return; }
            await clipboard.SetTextAsync(text);
            button.Content = "COPIED";
        }
        catch (Exception ex)
        {
            // The text is in the box, so the person can select it there.
            AppLogger.Instance.Error(ex, "Could not copy the setup of the assistant");
        }
    }
}
