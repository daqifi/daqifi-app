using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Logger;

namespace Daqifi.Desktop.ViewModels;

// Downstream-only: no upstream counterpart. A marker at this moment of the recording.
public partial class DaqifiViewModel
{
    /// <summary>The flag button of Live Graph. Logged Data names the marker later: now the user watches the experiment.</summary>
    [RelayCommand]
    private void AddMark()
    {
        if (LoggingManager.Instance.AddMark() is { } mark) { Plotter?.AddMark(mark); }
    }
}
