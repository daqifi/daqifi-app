using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.View;

namespace Daqifi.Desktop.ViewModels;

// Downstream-only: no upstream counterpart. A marker at this moment of the recording.
public partial class DaqifiViewModel
{
    /// <summary>The flag button of Live Graph. Logged Data names the marker later: now the user watches the experiment.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task AddMarkAsync()
    {
        if (LoggingManager.Instance.AddMark() is not { } mark) { return; }
        var save = SessionMarks.LastSave;
        Plotter?.AddMark(mark);
        if (await save || _isTellingOfUnsavedMarks) { return; }

        _isTellingOfUnsavedMarks = true;
        try
        {
            await _dialogService.ShowDialogAsync<ErrorDialog>(this, new ErrorDialogViewModel(
                $"The app could not save {mark.Name}. The recording goes on. The next marker saves this one too, or open "
                + "the recording in Logged Data and choose TRY AGAIN in its markers, before you quit."));
        }
        finally
        {
            _isTellingOfUnsavedMarks = false;
        }
    }

    private bool _isTellingOfUnsavedMarks;
}
