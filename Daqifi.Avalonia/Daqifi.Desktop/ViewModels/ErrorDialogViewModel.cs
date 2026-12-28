using CommunityToolkit.Mvvm.ComponentModel;

namespace Daqifi.Desktop.ViewModels;

public partial class ErrorDialogViewModel : ObservableObject
{
    #region Private Variables
    [ObservableProperty]
    private string _errorMessage;

    /// <summary>
    /// The window title. "Error" unless the caller names the event, as the connection-lost notice
    /// does (issue #888). Observable, like the message, so an open notice can change both when the
    /// event it reports has moved on (the board was connected again).
    /// </summary>
    // Downstream-only: upstream's title is fixed in the view.
    [ObservableProperty]
    private string _title;

    /// <summary>
    /// True when the open notice now reports good news (the board was connected again, issue
    /// #888): the view shows a green check mark instead of the red alert icon.
    /// </summary>
    // Downstream-only: upstream's icon is fixed in the view.
    [ObservableProperty]
    private bool _isGoodNews;

    /// <summary>
    /// True for an event that is not a failure of the app, such as a pulled cable (issue #888): the
    /// alert icon is amber, not red.
    /// </summary>
    // Downstream-only: upstream's icon is fixed in the view.
    public bool IsWarning { get; init; }
    #endregion

    #region Constructor
    public ErrorDialogViewModel(string errorMessage, string title = "Error")
    {
        ErrorMessage = errorMessage;
        Title = title;
    }
    #endregion
}