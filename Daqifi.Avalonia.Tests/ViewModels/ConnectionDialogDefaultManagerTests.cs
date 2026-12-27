using Daqifi.Desktop;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The app gives the connection dialog no <see cref="ConnectionManager"/>, so the dialog must take the
/// app's one. The other dialog tests give it their own, and so they can run in parallel.
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ConnectionDialogDefaultManagerTests
{
    [Fact]
    public void A_dialog_that_gets_no_manager_uses_the_one_of_the_app()
    {
        var previousHandler = ConnectionManager.Instance.DuplicateDeviceHandler;
        var viewModel = new ConnectionDialogViewModel(null!, null);
        try
        {
            Assert.Same(viewModel, ConnectionManager.Instance.DuplicateDeviceHandler?.Target);
        }
        finally
        {
            viewModel.Close();
            ConnectionManager.Instance.DuplicateDeviceHandler = previousHandler;
        }
    }
}
