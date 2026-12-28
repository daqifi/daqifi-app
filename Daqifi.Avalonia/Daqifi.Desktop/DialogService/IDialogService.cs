using System.Threading.Tasks;
using Avalonia.Controls;

namespace Daqifi.Desktop.DialogService;

/// <summary>
/// Abstracts ViewModels from Views.
///
/// Dialect note (recorded divergence, hal: dialog_service): WPF FrameworkElement
/// → Avalonia Control, and the sync ShowDialog becomes a Task-returning
/// ShowDialogAsync because Avalonia dialogs never block the UI thread.
///
/// Message boxes are NOT routed through this service. They go through
/// <see cref="Services.IMessageBoxService"/>, which owns the one live
/// MessageDialog path; the ShowMessageBoxAsync member this interface used to
/// carry had no callers.
/// </summary>
public interface IDialogService
{
    /// <summary>
    /// Registers a view.
    /// </summary>
    /// <param name="view">The View to register.</param>
    void Register(Control view);

    /// <summary>
    /// Unregisters a View.
    /// </summary>
    /// <param name="view">The View to unregister.</param>
    void Unregister(Control view);

    /// <summary>
    /// Shows a dialog.
    /// </summary>
    /// <typeparam name="T">The type of the dialog to show.</typeparam>
    /// <param name="ownerViewModel">The ViewModel that is the owner of the dialog.</param>
    /// <param name="viewModel">The ViewModel of the dialog itself.</param>
    Task<bool?> ShowDialogAsync<T>(object ownerViewModel, object viewModel) where T : Window;
}
