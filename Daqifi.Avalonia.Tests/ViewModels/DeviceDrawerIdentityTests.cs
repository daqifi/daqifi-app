using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #1150: the device drawer labelled the port path "IDENTIFIER", and SAVE NAME was enabled
/// while the NAME box held the name the device already has.
/// </summary>
[Collection(AppHostCollection.Name)]
public class DeviceDrawerIdentityTests
{
    [Theory]
    [InlineData(ConnectionType.Usb, "PORT")]
    [InlineData(ConnectionType.Wifi, "ADDRESS")]
    public void The_identifier_label_says_what_the_value_is(ConnectionType connection, string label)
    {
        using var tile = new DeviceTileViewModel(new RecordingStreamingDevice("SN-1150", connection));

        Assert.Equal(label, tile.IdentifierLabel);
    }

    private static (DaqifiViewModel Shell, RecordingStreamingDevice Device) DrawerOpenOn(string storedName)
    {
        Daqifi.Desktop.App.InitializeMobile();
        var device = new RecordingStreamingDevice("SN-1150") { FriendlyName = storedName };
        var shell = new DaqifiViewModel(new NullDialogService()) { SelectedDevice = device };
        // What DevicesPaneViewModel.OpenSettings does when the drawer opens.
        shell.SeedPendingFriendlyName(storedName);
        return (shell, device);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Lab Nyquist")]
    public void Save_name_is_disabled_until_the_name_changes(string storedName)
    {
        var (shell, _) = DrawerOpenOn(storedName);

        Assert.False(shell.SetFriendlyNameCommand.CanExecute(null));
        Assert.False(shell.HasFriendlyNameError);

        shell.PendingFriendlyName = "Rig A";
        Assert.True(shell.SetFriendlyNameCommand.CanExecute(null));
    }

    /// <summary>The box is trimmed before it is sent, so spaces around the stored name are no change.</summary>
    [Fact]
    public void Typing_the_stored_name_again_disables_save_name()
    {
        var (shell, _) = DrawerOpenOn("Lab Nyquist");
        shell.PendingFriendlyName = "Rig A";

        shell.PendingFriendlyName = "  Lab Nyquist ";

        Assert.False(shell.SetFriendlyNameCommand.CanExecute(null));
    }

    /// <summary>
    /// The device can report a new name while the user edits the box. SAVE NAME must then be judged
    /// against the new stored name, and the edit must stay in the box.
    /// </summary>
    /// <remarks>
    /// The test host has no Avalonia lifetime, so the view model's hop to the UI thread for
    /// <c>CanExecuteChanged</c> may never run here. This test checks the state that the hop reads.
    /// </remarks>
    [Fact]
    public void A_new_stored_name_is_judged_again_during_an_edit()
    {
        var (shell, device) = DrawerOpenOn("Lab Nyquist");
        shell.PendingFriendlyName = "Rig A";
        Assert.True(shell.SetFriendlyNameCommand.CanExecute(null));

        device.FriendlyName = "Rig A";
        device.Announce(nameof(IStreamingDevice.FriendlyName));

        Assert.Equal("Rig A", shell.PendingFriendlyName);
        Assert.False(shell.SetFriendlyNameCommand.CanExecute(null));
    }
}
