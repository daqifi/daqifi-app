using Daqifi.Core.Communication.Messages;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.ViewModels;
using Xunit;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;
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
        pane.NewDeviceItems.Single().IsSelected = false;

        Assert.Equal("Select a device to save this profile.", pane.SaveNewProfileBlockedReason);
        Assert.False(pane.SaveNewProfileCommand.CanExecute(null));

        pane.NewDeviceItems.Single().IsSelected = true;
        Assert.Equal(ProfilesPaneViewModel.SelectAChannelMessage, pane.SaveNewProfileBlockedReason);
        Assert.False(pane.SaveNewProfileCommand.CanExecute(null));

        pane.NewDeviceItems.Single().ChannelItems.Single().IsSelected = true;
        Assert.Equal(string.Empty, pane.SaveNewProfileBlockedReason);
        Assert.True(pane.SaveNewProfileCommand.CanExecute(null));

        pane.NewProfileName = "  ";
        Assert.Equal("Enter a name to save this profile.", pane.SaveNewProfileBlockedReason);
        Assert.False(pane.SaveNewProfileCommand.CanExecute(null));
    }

    /// <summary>#1267: most users have one board, so the form does not make them select it.</summary>
    [Fact]
    public void The_only_connected_device_is_selected_when_the_form_opens()
    {
        Connect("PROFILE-SAVE-REASON-ONLY");
        var pane = Pane();

        pane.OpenNewDrawerCommand.Execute(null);

        var item = Assert.Single(pane.NewDeviceItems);
        Assert.True(item.IsSelected);
        Assert.False(Assert.Single(item.ChannelItems).IsSelected);
        Assert.Equal(ProfilesPaneViewModel.SelectAChannelMessage, pane.SaveNewProfileBlockedReason);
    }

    [Fact]
    public void With_two_connected_devices_none_is_selected_when_the_form_opens()
    {
        Connect("PROFILE-SAVE-REASON-TWO-A");
        Connect("PROFILE-SAVE-REASON-TWO-B");
        var pane = Pane();

        pane.OpenNewDrawerCommand.Execute(null);

        Assert.Equal(2, pane.NewDeviceItems.Count);
        Assert.DoesNotContain(pane.NewDeviceItems, item => item.IsSelected);
        Assert.Equal("Select a device to save this profile.", pane.SaveNewProfileBlockedReason);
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

        pane.NewDeviceItems.Single().IsSelected = false;
        var afterClear = announced;
        Assert.True(afterClear > afterOpen, "Clearing a device did not announce the reason.");

        pane.NewDeviceItems.Single().IsSelected = true;
        var afterDevice = announced;
        Assert.True(afterDevice > afterClear, "Selecting a device did not announce the reason.");

        pane.NewDeviceItems.Single().ChannelItems.Single().IsSelected = true;
        var afterSelect = announced;
        Assert.True(afterSelect > afterDevice, "Selecting a channel did not announce the reason.");

        pane.NewProfileName = string.Empty;
        Assert.True(announced > afterSelect, "Clearing the name did not announce the reason.");
    }

    /// <summary>
    /// A second + ADD PROFILE builds a new device list with no channel selected. The view must hear the reason
    /// after that, not only before it, or it keeps the empty reason of the form it replaced.
    /// </summary>
    [Fact]
    public void Opening_the_form_again_announces_the_reason_of_the_new_form()
    {
        Connect("PROFILE-SAVE-REASON-REOPEN");
        var pane = Pane();
        pane.OpenNewDrawerCommand.Execute(null);
        Choose(pane.NewDeviceItems.Single());
        Assert.Equal(string.Empty, pane.SaveNewProfileBlockedReason);
        string? lastAnnounced = null;
        pane.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProfilesPaneViewModel.SaveNewProfileBlockedReason))
                lastAnnounced = pane.SaveNewProfileBlockedReason;
        };

        pane.OpenNewDrawerCommand.Execute(null);

        Assert.Equal(ProfilesPaneViewModel.SelectAChannelMessage, lastAnnounced);
    }

    /// <summary>
    /// Review of #1014: the user follows "Connect a device to save a profile." The phone keeps the
    /// new-profile form open across tabs, so on return the form must list the board and keep the
    /// name. It used to keep the device list it read when it opened, so SAVE stayed disabled with
    /// nothing to select. The form selects a board that connects alone, as it does when it opens.
    /// </summary>
    [Fact]
    public void Connecting_a_device_while_the_form_is_open_lists_it_and_keeps_the_draft()
    {
        var pane = Pane();
        pane.OpenNewDrawerCommand.Execute(null);
        pane.NewProfileName = "Bench draft";
        pane.NewProfileFrequency = 250;
        Assert.Equal("Connect a device to save a profile.", pane.SaveNewProfileBlockedReason);

        // The phone's tab change: the new-profile form has nothing to save, so it stays open.
        Assert.Null(Daqifi.Avalonia.Views.Mobile.MobileProfileEdit.SaveOnLeave(pane));
        string? lastAnnounced = null;
        pane.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProfilesPaneViewModel.SaveNewProfileBlockedReason))
                lastAnnounced = pane.SaveNewProfileBlockedReason;
        };
        var device = Connect("PROFILE-SAVE-REASON-LATE");

        Assert.True(pane.IsDrawerOpen);
        var item = Assert.Single(pane.NewDeviceItems);
        Assert.Same(device, item.Device);
        Assert.True(item.IsSelected);
        Assert.Equal(ProfilesPaneViewModel.SelectAChannelMessage, pane.SaveNewProfileBlockedReason);
        Assert.Equal(ProfilesPaneViewModel.SelectAChannelMessage, lastAnnounced);
        Assert.Equal("Bench draft", pane.NewProfileName);
        Assert.Equal(250, pane.NewProfileFrequency);

        Assert.False(pane.SaveNewProfileCommand.CanExecute(null));
        item.ChannelItems.Single().IsSelected = true;
        Assert.Equal(string.Empty, pane.SaveNewProfileBlockedReason);
        Assert.True(pane.SaveNewProfileCommand.CanExecute(null));
    }

    /// <summary>A selection survives another board connecting; a board that disconnects leaves the list.</summary>
    [Fact]
    public void A_connection_change_keeps_the_selection_of_a_board_that_is_still_connected()
    {
        var first = Connect("PROFILE-SAVE-REASON-FIRST");
        var pane = Pane();
        pane.OpenNewDrawerCommand.Execute(null);
        Choose(pane.NewDeviceItems.Single());

        // The second board is not selected when it connects, or when the first one leaves.
        var second = Connect("PROFILE-SAVE-REASON-SECOND");
        Assert.Equal(2, pane.NewDeviceItems.Count);
        Assert.True(pane.NewDeviceItems.Single(i => ReferenceEquals(i.Device, first)).IsSelected);
        Assert.Equal(string.Empty, pane.SaveNewProfileBlockedReason);

        ConnectionManager.Instance.UnregisterConnectedDevice(first);
        Assert.Same(second, Assert.Single(pane.NewDeviceItems).Device);
        Assert.Equal("Select a device to save this profile.", pane.SaveNewProfileBlockedReason);
        Assert.False(pane.SaveNewProfileCommand.CanExecute(null));
    }

    /// <summary>The phone can register a device from another thread, and the list is bound to the form.</summary>
    [Fact]
    public void A_connect_on_another_thread_changes_the_open_form_on_the_ui_thread_only()
    {
        var pane = Pane();
        pane.OpenNewDrawerCommand.Execute(null);
        var ui = new TestUiThread();
        pane.UiThread = ui;
        var changedOnUiThread = new List<bool>();
        pane.NewDeviceItems.CollectionChanged += (_, _) => changedOnUiThread.Add(ui.IsCurrent);

        Connect("PROFILE-SAVE-REASON-THREAD");
        Assert.Empty(pane.NewDeviceItems);

        ui.RunPosted();
        Assert.Single(pane.NewDeviceItems);
        Assert.Equal([true], changedOnUiThread);
    }

    /// <summary>Only an open new-profile form follows the devices: a closed form is built again when it opens.</summary>
    [Fact]
    public void A_closed_form_does_not_follow_the_devices()
    {
        var pane = Pane();

        Connect("PROFILE-SAVE-REASON-CLOSED");

        Assert.Empty(pane.NewDeviceItems);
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

    private IStreamingDevice Connect(string serial)
    {
        var device = new BenchDevice { Name = serial, DeviceSerialNo = serial };
        device.DataChannels.Add(new AnalogChannel(device, new CoreAnalogChannel(0)) { Name = "AI0" });
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
        return device;
    }

    /// <summary>Selects the device and its channel: a profile needs a channel to be saved (#1002).</summary>
    private static void Choose(NewProfileDeviceItem item)
    {
        item.IsSelected = true;
        item.ChannelItems.Single().IsSelected = true;
    }

    private sealed class BenchDevice : AbstractStreamingDevice
    {
        public override ConnectionType ConnectionType => ConnectionType.Usb;

        protected override void SendMessage(IOutboundMessage<string> message) { }
    }
}
