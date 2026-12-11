using Daqifi.Core.Communication.Messages;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// #1008: SAVE PROFILE was disabled with no reason near it. On a phone with no device, the only hint
/// was "No devices currently connected." far above the button. The form now says why under the
/// button, and the reason is the rule that disables it, so the two cannot differ.
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ProfileSaveReasonTests : IDisposable
{
    private const string DesktopProfilesView = "Daqifi.Avalonia/Daqifi.Desktop/View/ProfilesPane.axaml";
    private const string MobileProfilesView = "Daqifi.Avalonia/Views/Mobile/ProfilesMobileView.axaml";

    private readonly List<ProfilesPaneViewModel> _panes = [];
    private readonly List<IStreamingDevice> _registered = [];

    public ProfileSaveReasonTests() => Daqifi.Desktop.App.InitializeMobile();

    public void Dispose()
    {
        foreach (var pane in _panes) pane.Cleanup();
        foreach (var device in _registered)
        {
            try { ConnectionManager.Instance.UnregisterConnectedDevice(device); } catch { /* best-effort cleanup */ }
        }
    }

    [Fact]
    public void With_no_device_connected_the_form_says_to_connect_one()
    {
        var pane = Pane();

        pane.OpenNewDrawerCommand.Execute(null);

        Assert.Empty(pane.NewDeviceItems);
        Assert.Equal("Connect a device to save a profile.", pane.SaveNewProfileBlockedReason);
        Assert.False(pane.SaveNewProfileCommand.CanExecute(null));
    }

    [Fact]
    public void Each_missing_input_gives_its_reason_and_a_complete_form_gives_none()
    {
        Connect("PROFILE-SAVE-REASON");
        var pane = Pane();
        pane.OpenNewDrawerCommand.Execute(null);

        Assert.Equal("Select a device to save this profile.", pane.SaveNewProfileBlockedReason);
        Assert.False(pane.SaveNewProfileCommand.CanExecute(null));

        pane.NewDeviceItems.Single().IsSelected = true;
        Assert.Equal(string.Empty, pane.SaveNewProfileBlockedReason);
        Assert.True(pane.SaveNewProfileCommand.CanExecute(null));

        pane.NewProfileName = "  ";
        Assert.Equal("Enter a name to save this profile.", pane.SaveNewProfileBlockedReason);
        Assert.False(pane.SaveNewProfileCommand.CanExecute(null));
    }

    /// <summary>The line under the button reads a computed property, so each change must announce it.</summary>
    [Fact]
    public void The_reason_is_announced_when_the_form_changes()
    {
        Connect("PROFILE-SAVE-REASON-NOTIFY");
        var pane = Pane();
        var announced = 0;
        pane.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProfilesPaneViewModel.SaveNewProfileBlockedReason)) announced++;
        };

        pane.OpenNewDrawerCommand.Execute(null);
        var afterOpen = announced;
        Assert.True(afterOpen > 0, "Opening the form did not announce the reason.");

        pane.NewDeviceItems.Single().IsSelected = true;
        var afterSelect = announced;
        Assert.True(afterSelect > afterOpen, "Selecting a device did not announce the reason.");

        pane.NewProfileName = string.Empty;
        Assert.True(announced > afterSelect, "Clearing the name did not announce the reason.");
    }

    /// <summary>
    /// A second + ADD PROFILE builds a new, unselected device list. The view must hear the reason
    /// after that, not only before it, or it keeps the empty reason of the form it replaced.
    /// </summary>
    [Fact]
    public void Opening_the_form_again_announces_the_reason_of_the_new_form()
    {
        Connect("PROFILE-SAVE-REASON-REOPEN");
        var pane = Pane();
        pane.OpenNewDrawerCommand.Execute(null);
        pane.NewDeviceItems.Single().IsSelected = true;
        string? lastAnnounced = null;
        pane.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProfilesPaneViewModel.SaveNewProfileBlockedReason))
                lastAnnounced = pane.SaveNewProfileBlockedReason;
        };

        pane.OpenNewDrawerCommand.Execute(null);

        Assert.Equal("Select a device to save this profile.", lastAnnounced);
    }

    [Theory]
    [InlineData(DesktopProfilesView)]
    [InlineData(MobileProfilesView)]
    public void Both_views_show_the_reason(string view) =>
        BindingFacts.AssertBinds(view, "Text=\"{Binding SaveNewProfileBlockedReason}\"");

    private ProfilesPaneViewModel Pane()
    {
        var pane = new ProfilesPaneViewModel();
        _panes.Add(pane);
        return pane;
    }

    private void Connect(string serial)
    {
        var device = new BenchDevice { Name = serial, DeviceSerialNo = serial };
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
    }

    private sealed class BenchDevice : AbstractStreamingDevice
    {
        public override ConnectionType ConnectionType => ConnectionType.Usb;

        protected override void SendMessage(IOutboundMessage<string> message) { }
    }
}
