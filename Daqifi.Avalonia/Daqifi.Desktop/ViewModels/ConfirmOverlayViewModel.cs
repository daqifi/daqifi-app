using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// Reusable view model for the in-pane dark confirm overlay — the destructive-action
/// confirmation pattern shared by the logged-data and profiles panes. It replaces the MahApps
/// MessageDialog (white card / blue theme) which clashed with the dark, tile-based design system.
/// <para>
/// Owns the bound overlay state (<see cref="IsOpen"/>, <see cref="Title"/>, <see cref="Message"/>,
/// <see cref="AffirmativeLabel"/>, <see cref="AffirmativeIsDestructive"/>), the affirmative/negative
/// commands, and an awaitable <see cref="ShowAsync"/> built on a
/// <see cref="TaskCompletionSource{TResult}"/>. Extracted from <c>DaqifiViewModel</c> (issue #592).
/// </para>
/// <para>
/// It is WPF-free — no <c>Application.Current</c>, dispatcher, or singletons — so a host view model
/// exposes it as a nested bindable property (<c>ConfirmOverlay</c>) and the overlay binds to
/// <c>ConfirmOverlay.*</c>; the result resolves when the two commands fire. That keeps the class
/// unit-testable in isolation: await <see cref="ShowAsync"/> and execute a command.
/// </para>
/// </summary>
public partial class ConfirmOverlayViewModel : ObservableObject
{
    #region Observable Properties
    /// <summary>True while the confirm overlay is visible.</summary>
    [ObservableProperty] private bool _isOpen;

    /// <summary>Title shown at the top of the confirm overlay card.</summary>
    [ObservableProperty] private string _title = string.Empty;

    /// <summary>Body message shown in the confirm overlay card.</summary>
    [ObservableProperty] private string _message = string.Empty;

    /// <summary>Label shown on the affirmative button of the confirm overlay (e.g. "DELETE").</summary>
    [ObservableProperty] private string _affirmativeLabel = "OK";

    /// <summary>
    /// When true, the affirmative button uses the danger style (red outline) instead of the
    /// accent style (filled blue). Set by destructive callers of <see cref="ShowAsync"/>.
    /// </summary>
    [ObservableProperty] private bool _affirmativeIsDestructive;

    /// <summary>Label of a second action beside the affirmative one, or null for a question with one action.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAlternative))]
    private string? _alternativeLabel;

    /// <summary>True for a question with two actions (<see cref="ShowChoiceAsync"/>). Only the phone shows those.</summary>
    public bool HasAlternative => AlternativeLabel is not null;
    #endregion

    #region Private Fields
    private TaskCompletionSource<bool>? _confirmTcs;
    private Action? _pickAlternative;
    #endregion

    #region Commands
    /// <summary>
    /// Resolves the pending <see cref="ShowAsync"/> task with <c>true</c>.
    /// Bound to the affirmative button.
    /// </summary>
    public IRelayCommand AffirmativeCommand { get; }

    /// <summary>
    /// Resolves the pending <see cref="ShowAsync"/> task with <c>false</c>.
    /// Bound to the cancel button and the scrim.
    /// </summary>
    public IRelayCommand NegativeCommand { get; }

    /// <summary>Answers a question of <see cref="ShowChoiceAsync"/> with its second action.</summary>
    public IRelayCommand AlternativeCommand { get; }
    #endregion

    #region Constructor
    /// <summary>Initializes the overlay view model and wires the affirmative/negative commands.</summary>
    public ConfirmOverlayViewModel()
    {
        AffirmativeCommand = new RelayCommand(() => Complete(true));
        NegativeCommand = new RelayCommand(() => Complete(false));
        AlternativeCommand = new RelayCommand(() =>
        {
            _pickAlternative?.Invoke();
            Complete(true);
        });
    }
    #endregion

    #region Public Methods
    /// <summary>
    /// Opens the confirm overlay with the supplied content and returns a task that resolves to
    /// <c>true</c> when the user chooses the affirmative button and <c>false</c> when they cancel
    /// (cancel button, scrim, or a host reset via <see cref="Cancel"/>).
    /// </summary>
    /// <param name="title">Title shown at the top of the card.</param>
    /// <param name="message">Body message shown in the card.</param>
    /// <param name="affirmativeLabel">Label for the affirmative button (e.g. "DELETE").</param>
    /// <param name="isDestructive">When true, the affirmative button uses the danger style.</param>
    public Task<bool> ShowAsync(
        string title,
        string message,
        string affirmativeLabel = "OK",
        bool isDestructive = false)
    {
        AlternativeLabel = null;
        _pickAlternative = null;
        return Show(title, message, affirmativeLabel, isDestructive);
    }

    /// <summary>Asks a question with two actions and CANCEL. The second action has the danger style.</summary>
    public async Task<ConfirmChoice> ShowChoiceAsync(
        string title, string message, string affirmativeLabel, string alternativeLabel)
    {
        var choice = ConfirmChoice.Affirmative;
        AlternativeLabel = alternativeLabel;
        _pickAlternative = () => choice = ConfirmChoice.Alternative;
        return await Show(title, message, affirmativeLabel, isDestructive: false) ? choice : ConfirmChoice.Cancel;
    }

    private Task<bool> Show(string title, string message, string affirmativeLabel, bool isDestructive)
    {
        // Defensive: if a prior confirm is somehow still pending, cancel it with a negative so the
        // previous awaiter unwinds cleanly before this new one opens.
        _confirmTcs?.TrySetResult(false);

        // RunContinuationsAsynchronously avoids re-entrancy/deadlocks when the awaiter resumes
        // synchronously on the UI thread from inside the command handler that completes the task.
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _confirmTcs = answer;
        Title = title;
        Message = message;
        AffirmativeLabel = affirmativeLabel;
        AffirmativeIsDestructive = isDestructive;
        IsOpen = true;
        // Not the field: an answer that comes as soon as IsOpen is set has already cleared it.
        return answer.Task;
    }

    /// <summary>
    /// Cancels any pending confirmation, resolving its awaiter with <c>false</c> and closing the
    /// overlay. Used by host reset/close paths (pane navigation, view unload) so an in-flight
    /// awaiter is not stranded. Safe to call when nothing is pending.
    /// </summary>
    public void Cancel() => Complete(false);
    #endregion

    #region Private Methods
    private void Complete(bool result)
    {
        IsOpen = false;
        var tcs = _confirmTcs;
        _confirmTcs = null;
        _pickAlternative = null;
        tcs?.TrySetResult(result);
    }
    #endregion
}

/// <summary>The answer to <see cref="ConfirmOverlayViewModel.ShowChoiceAsync"/>.</summary>
public enum ConfirmChoice
{
    Cancel,
    Affirmative,
    Alternative,
}
