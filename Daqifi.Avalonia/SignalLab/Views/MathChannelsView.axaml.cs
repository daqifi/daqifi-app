using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Daqifi.SignalLab.Views;

/// <summary>The math channels in the legend of the live graph, with their editor.</summary>
public partial class MathChannelsView : UserControl
{
    public MathChannelsView() => InitializeComponent();

    private Flyout Editor => (Flyout)Resources["Editor"]!;

    /// <summary>Whether the editor shows. For the bench, as are the two members after it.</summary>
    public bool IsEditorOpen => Editor.IsOpen;

    public Control? EditorContent => Editor.Content as Control;

    public void CloseEditor() => Editor.Hide();

    private MathChannelsViewModel? Math => DataContext as MathChannelsViewModel;

    private void OnAddClick(object? sender, RoutedEventArgs e)
    {
        Math?.BeginAdd();
        Editor.ShowAt(AddButton);
        FormulaBox.Focus();
    }

    private void OnEditClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: MathChannelViewModel channel }) { return; }
        Math?.BeginEdit(channel);
        // A flyout takes the data context of its button. This one belongs to the channel and not to the editor.
        Editor.ShowAt(AddButton);
        FormulaBox.Focus();
    }

    // The first push asks and the second one deletes.
    private void OnDeleteClick(object? sender, RoutedEventArgs e)
    {
        if (Math is { IsAskingDelete: true }) { HideAfterCommand(); }
    }

    // Enter in a box saves. The flyout has a window of its own, where IsDefault of the button does not get the key.
    private void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.Source is not TextBox || Math is not { } math) { return; }
        e.Handled = true;
        if (math.IsAskingDelete || !math.SaveCommand.CanExecute(null)) { return; }
        Editor.Hide();
        math.SaveCommand.Execute(null);
    }

    private void OnEditorDone(object? sender, RoutedEventArgs e) => HideAfterCommand();

    // The command of a button runs after its Click. A button in a closed flyout has lost its command by then.
    private void HideAfterCommand() => Dispatcher.UIThread.Post(Editor.Hide);

    // Where the caret is, with a space before it when a name or a number is there.
    private void OnInputNameClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: string name }) { return; }
        var text = FormulaBox.Text ?? string.Empty;
        var at = System.Math.Clamp(FormulaBox.CaretIndex, 0, text.Length);
        var added = at > 0 && (char.IsLetterOrDigit(text[at - 1]) || text[at - 1] is ']' or ')') ? $" {name}" : name;
        FormulaBox.Text = text.Insert(at, added);
        FormulaBox.CaretIndex = at + added.Length;
        FormulaBox.Focus();
    }
}
