using Daqifi.Desktop.UpdateVersion;
using Xunit;

namespace Daqifi.Avalonia.Tests.UpdateVersion;

/// <summary>
/// #769: which windows hold an app update's restart. Only a window the user can see and close
/// does: not the main window, not a hidden window, and not a window that is closing (the update's
/// own question gives its OK while it closes). Each change in the other windows goes to the log.
/// </summary>
public class UpdateWindowCheckTests
{
    private static readonly OpenWindow Main = new("MainWindow", "Settings", true, IsVisible: true, IsClosing: false, null);

    private readonly List<OpenWindow> _windows = [Main];
    private readonly RecordingAppLogger _logger = new();
    private readonly UpdateWindowCheck _check;

    public UpdateWindowCheckTests() => _check = new UpdateWindowCheck(() => _windows, _logger);

    [Fact]
    public void MainWindowAlone_HoldsNothing_AndLogsNothing()
    {
        Assert.Null(_check.FindHolding());
        Assert.Empty(_logger.Informations);
    }

    [Fact]
    public void VisibleWindow_Holds_AndIsLoggedWithItsDetails()
    {
        var export = new OpenWindow("ExportDialog", "Export Logging Session", false, IsVisible: true, IsClosing: false, "MainWindow");
        _windows.Add(export);

        Assert.Equal(export, _check.FindHolding());
        var line = Assert.Single(_logger.Informations);
        Assert.Contains("holding the restart: ExportDialog \"Export Logging Session\" (visible: True, closing: False, owner: MainWindow)", line);
        Assert.Contains("ignored: none", line);
    }

    [Fact]
    public void HiddenWindow_DoesNotHold_ButIsLogged()
    {
        _windows.Add(new OpenWindow("SplashWindow", "DAQiFi", false, IsVisible: false, IsClosing: false, null));

        Assert.Null(_check.FindHolding());
        var line = Assert.Single(_logger.Informations);
        Assert.Contains("holding the restart: none", line);
        Assert.Contains("ignored: SplashWindow \"DAQiFi\" (visible: False, closing: False, owner: none)", line);
    }

    [Fact]
    public void ClosingWindow_DoesNotHold()
    {
        _windows.Add(new OpenWindow("MessageDialog", "Update", false, IsVisible: true, IsClosing: true, "MainWindow"));

        Assert.Null(_check.FindHolding());
    }

    [Fact]
    public void SameWindows_AreLoggedOnce_AndEachChangeAgain()
    {
        var firmware = new OpenWindow("FirmwareDialog", "Firmware Settings", false, IsVisible: true, IsClosing: false, "ConnectionDialog");
        _windows.Add(firmware);

        _check.FindHolding();
        _check.FindHolding();
        Assert.Single(_logger.Informations);

        _windows.Remove(firmware);
        _check.FindHolding();
        Assert.Single(_logger.Informations);   // no other window: nothing to say

        _windows.Add(firmware);
        _check.FindHolding();
        Assert.Equal(2, _logger.Informations.Count);
    }
}
